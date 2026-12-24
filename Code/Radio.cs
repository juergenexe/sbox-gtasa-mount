namespace GtaSa;

/// <summary>
/// San Andreas' radio stations, read from audio/streams. Each station file is a run of tracks, each an 8068-byte
/// header (beat markers, then the Ogg's length and sample rate) followed by an Ogg Vorbis file, all XORed with a
/// fixed 16-byte key. A station starts with DJ chatter and station IDs; after that every song is its main part,
/// then its DJ intros, then its outros.
/// </summary>
internal sealed class RadioLibrary
{
	public sealed record Track( string File, long Offset, int Length );

	public sealed class Song
	{
		public Track Main;
		public List<Track> Intros = new();
		public List<Track> Outros = new();
	}

	public sealed class Station
	{
		public string Name;
		public bool Talk;
		public List<Song> Songs = new();
		public List<Track> Chatter = new();
	}

	/// <summary>The stations in the order the game tunes through them.</summary>
	static readonly (string File, string Name)[] StationFiles =
	[
		("ch", "Playback FM"), ("co", "K-Rose"), ("cr", "K-DST"), ("ds", "Bounce FM"), ("hc", "SF-UR"),
		("mh", "Radio Los Santos"), ("mr", "Radio X"), ("nj", "CSR 103.9"), ("re", "K-Jah West"),
		("rg", "Master Sounds 98.3"), ("tk", "WCTR"),
	];

	/// <summary>
	/// How many of each song's extra tracks are intros, per station (the rest are outros). Measured from the Steam
	/// release: an outro fades out to silence. Halfway is the fallback for a release whose songs don't line up.
	/// </summary>
	static readonly Dictionary<string, string> IntroCounts = new()
	{
		["ch"] = "33333333333",
		["co"] = "333333333333333",
		["cr"] = "33333333333333",
		["ds"] = "33333333333333",
		["hc"] = "2222222222222222",
		["mh"] = "33333323332321",
		["mr"] = "3333333333331",
		["nj"] = "3333333333333",
		["re"] = "33333333323333",
		["rg"] = "33333333333",
	};

	static readonly byte[] Key = [0xEA, 0x3A, 0xC4, 0xA1, 0x9A, 0xA8, 0x14, 0xF3, 0x48, 0xB0, 0xD7, 0x23, 0x9D, 0xE8, 0xFF, 0xF1];
	const int HeaderSize = 8068;
	const int MinTrack = 20_000;   // a few tracks are empty placeholders
	const int MinSong = 500_000;   // a song's main part is a couple of megabytes

	public List<Station> Stations { get; } = new();
	public List<Track> Adverts { get; } = new();

	readonly Func<string, Func<Stream>> open;

	RadioLibrary( Func<string, Func<Stream>> open ) => this.open = open;

	public static RadioLibrary Read( Func<string, Func<Stream>> open )
	{
		var radio = new RadioLibrary( open );
		foreach ( var (file, name) in StationFiles )
		{
			try
			{
				var tracks = radio.Index( file );
				if ( tracks.Count > 0 ) radio.Stations.Add( Group( file, name, tracks ) );
			}
			catch ( Exception e ) { Log.Warning( $"[gtasa] Radio station {name}: {e.Message}" ); }
		}

		try { radio.Adverts.AddRange( radio.Index( "adverts" ) ); }
		catch ( Exception e ) { Log.Warning( $"[gtasa] Radio adverts: {e.Message}" ); }

		return radio;
	}

	List<Track> Index( string file )
	{
		var tracks = new List<Track>();
		var opener = open( file );
		if ( opener is null ) return tracks;

		using var stream = opener();
		var head = new byte[4];
		long offset = 0;
		while ( offset + HeaderSize <= stream.Length )
		{
			stream.Position = offset + 8000;
			stream.ReadExactly( head );
			Decrypt( head, offset + 8000 );
			var length = BitConverter.ToInt32( head );
			if ( length <= 0 || offset + HeaderSize + length > stream.Length ) break;

			if ( length >= MinTrack ) tracks.Add( new Track( file, offset + HeaderSize, length ) );
			offset += HeaderSize + length;
		}
		return tracks;
	}

	static Station Group( string file, string name, List<Track> tracks )
	{
		var station = new Station { Name = name, Talk = !IntroCounts.ContainsKey( file ) };

		// Talk radio runs in file order: every track is its own segment.
		if ( station.Talk )
		{
			station.Songs.AddRange( tracks.Select( t => new Song { Main = t } ) );
			return station;
		}

		bool IsMain( int i )
		{
			var next = tracks.Skip( i + 1 ).Take( 3 ).ToList();
			return tracks[i].Length > MinSong && next.Count > 0 && tracks[i].Length > 3 * next.Max( t => t.Length );
		}

		var at = 0;
		while ( at < tracks.Count && !IsMain( at ) ) station.Chatter.Add( tracks[at++] );

		var extras = new List<List<Track>>();
		while ( at < tracks.Count )
		{
			var song = new Song { Main = tracks[at++] };
			var rest = new List<Track>();
			while ( at < tracks.Count && !IsMain( at ) ) rest.Add( tracks[at++] );
			station.Songs.Add( song );
			extras.Add( rest );
		}

		var counts = IntroCounts[file];
		for ( var i = 0; i < station.Songs.Count; i++ )
		{
			var rest = extras[i];
			var intros = counts.Length == station.Songs.Count ? counts[i] - '0' : (rest.Count + 1) / 2;
			intros = Math.Clamp( intros, 0, rest.Count );
			station.Songs[i].Intros.AddRange( rest.Take( intros ) );
			station.Songs[i].Outros.AddRange( rest.Skip( intros ) );
		}

		return station;
	}

	/// <summary>One track as a plain Ogg Vorbis file. Safe to call off the main thread.</summary>
	public byte[] Read( Track track )
	{
		using var stream = open( track.File )?.Invoke();
		if ( stream is null ) return null;

		var data = new byte[track.Length];
		stream.Position = track.Offset;
		stream.ReadExactly( data );
		Decrypt( data, track.Offset );
		return data;
	}

	static void Decrypt( Span<byte> data, long offset )
	{
		for ( var i = 0; i < data.Length; i++ )
			data[i] ^= Key[(int)((offset + i) % Key.Length)];
	}
}

/// <summary>
/// The car radio. Whoever is driving hears it, like in San Andreas: Reload (R) tunes to the next station, and past the
/// last one the radio is off. Songs play with their DJ intros and outros, with station chatter and adverts between.
/// </summary>
[Hide]
public sealed class GtaRadio : Component
{
	public const int Off = -1;
	const int Unset = -2;

	/// <summary>The station this car is tuned to. Left unset, a station is picked when someone first gets in.</summary>
	[Property] public int Station { get; set; } = Unset;
	[Property, Range( 0, 1 )] public float Volume { get; set; } = 0.8f;

	/// <summary>Where each station is in its playlist, shared by every car like a real broadcast.</summary>
	static readonly Dictionary<int, int> songCursor = new();

	const string Folder = "gtasa_radio";

	BaseChair seat;
	bool listening, finished, preparing, seekIntoFirst, retunePending;
	int generation, slot;
	MusicPlayer playing, queued;
	string playingFile, queuedFile;
	readonly Queue<RadioLibrary.Track> upcoming = new();
	TimeUntil retuneAt;
	TimeSince sinceBanner = 100;
	SoundHandle hiss; // the static between stations: a looping sound, so it has to be stopped

	static RadioLibrary Library => (Sandbox.Mounting.Directory.Get( "gtasa" ) as GtaSaMount)?.Radio;

	protected override void OnStart() => seat = GetComponentInChildren<BaseChair>( true, true );

	protected override void OnDisabled()
	{
		listening = false;
		StopAll();
	}

	protected override void OnUpdate()
	{
		var driver = seat.IsValid() ? seat.GetOccupant() : null;
		var local = driver.IsValid() && !driver.IsProxy;

		if ( local != listening )
		{
			listening = local;
			StopAll();
			if ( !local ) return;

			var stations = Library?.Stations.Count ?? 0;
			if ( stations == 0 ) { listening = false; return; }
			if ( Station == Unset || Station >= stations ) Station = Random.Shared.Int( 0, stations - 1 );
			Retune( 0.3f );
		}

		if ( !listening ) return;

		// R or the mouse wheel tunes through the stations and "off", like the game on PC.
		if ( Input.Pressed( "reload" ) ) Step( 1 );
		else if ( Input.MouseWheel.y > 0 ) Step( 1 );
		else if ( Input.MouseWheel.y < 0 ) Step( -1 );

		if ( retunePending && retuneAt )
		{
			retunePending = false;
			StopHiss();
			Tune();
		}

		Advance();
		DrawBanner();
	}

	void Retune( float delay )
	{
		retunePending = true;
		retuneAt = delay;
		sinceBanner = 0;
	}

	void Tune()
	{
		StopAll();
		var station = CurrentStation();
		if ( station is null ) return;

		// Tuning in lands in the middle of a song, then the station carries on from there.
		var song = NextSong( station );
		upcoming.Enqueue( song.Main );
		if ( song.Outros.Count > 0 ) upcoming.Enqueue( Random.Shared.FromList( song.Outros ) );
		seekIntoFirst = !station.Talk;
		_ = Prepare( startNow: true );
	}

	RadioLibrary.Station CurrentStation()
	{
		var stations = Library?.Stations;
		return stations is null || Station < 0 || Station >= stations.Count ? null : stations[Station];
	}

	RadioLibrary.Song NextSong( RadioLibrary.Station station )
	{
		if ( !songCursor.TryGetValue( Station, out var cursor ) )
			cursor = Random.Shared.Int( 0, station.Songs.Count - 1 );
		songCursor[Station] = (cursor + 1) % station.Songs.Count;
		return station.Songs[cursor % station.Songs.Count];
	}

	/// <summary>Queue what comes after the current song: maybe the DJ, maybe an advert, then the next song.</summary>
	void QueueMore()
	{
		var station = CurrentStation();
		if ( station is null ) return;

		if ( station.Talk )
		{
			upcoming.Enqueue( NextSong( station ).Main );
			return;
		}

		if ( station.Chatter.Count > 0 && Random.Shared.Float() < 0.45f )
			upcoming.Enqueue( Random.Shared.FromList( station.Chatter ) );
		var adverts = Library?.Adverts;
		if ( adverts?.Count > 0 && Random.Shared.Float() < 0.25f )
			upcoming.Enqueue( Random.Shared.FromList( adverts ) );

		var song = NextSong( station );
		if ( song.Intros.Count > 0 ) upcoming.Enqueue( Random.Shared.FromList( song.Intros ) );
		upcoming.Enqueue( song.Main );
		if ( song.Outros.Count > 0 ) upcoming.Enqueue( Random.Shared.FromList( song.Outros ) );
	}

	void Advance()
	{
		if ( playing is null )
		{
			if ( !preparing && !retunePending && Station != Off ) _ = Prepare( startNow: true );
			return;
		}

		var duration = playing.Duration;
		if ( seekIntoFirst && duration > 0 )
		{
			seekIntoFirst = false;
			playing.Seek( duration * Random.Shared.Float( 0.1f, 0.6f ) );
		}

		var remaining = duration > 0 ? duration - playing.PlaybackTime : float.MaxValue;
		if ( queued is null && !preparing && remaining < 5 ) _ = Prepare( startNow: false );

		if ( finished || remaining <= 0.03f )
		{
			Release( ref playing, ref playingFile );
			finished = false;
			if ( queued is not null )
			{
				playing = queued;
				playingFile = queuedFile;
				queued = null;
				queuedFile = null;
				Hook( playing );
				playing.Volume = Volume;
				playing.Paused = false;
			}
		}
	}

	/// <summary>Decrypt the next track off the main thread, write it to the data folder and open it.</summary>
	async Task Prepare( bool startNow )
	{
		if ( upcoming.Count == 0 ) QueueMore();
		if ( upcoming.Count == 0 || Library is not { } library ) return;

		var track = upcoming.Dequeue();
		var wanted = generation;
		preparing = true;
		try
		{
			var data = await GameTask.RunInThreadAsync( () => library.Read( track ) );
			if ( wanted != generation || !listening || data is null ) return;

			FileSystem.Data.CreateDirectory( Folder );
			var file = $"{Folder}/{slot++ % 4}.ogg";
			FileSystem.Data.WriteAllBytes( file, data );
			var player = MusicPlayer.Play( FileSystem.Data, file );
			if ( player is null ) return;
			player.ListenLocal = true;

			if ( startNow && playing is null )
			{
				playing = player;
				playingFile = file;
				player.Volume = Volume;
				Hook( player );
			}
			else
			{
				player.Volume = 0;
				player.Paused = true;
				queued = player;
				queuedFile = file;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] Radio: {e.Message}" );
		}
		finally
		{
			if ( wanted == generation ) preparing = false;
		}
	}

	void Hook( MusicPlayer player ) => player.OnFinished += () => { if ( player == playing ) finished = true; };

	void StopAll()
	{
		generation++;
		preparing = false;
		finished = false;
		seekIntoFirst = false;
		upcoming.Clear();
		StopHiss();
		Release( ref playing, ref playingFile );
		Release( ref queued, ref queuedFile );
	}

	static void Release( ref MusicPlayer player, ref string file )
	{
		if ( player is not null )
		{
			player.Stop();
			player.Dispose();
			player = null;
		}

		if ( file is not null )
		{
			try { FileSystem.Data.DeleteFile( file ); } catch { }
			file = null;
		}
	}

	void Step( int direction )
	{
		var count = Library?.Stations.Count ?? 0;
		if ( count == 0 ) return;
		var dial = Station < 0 || Station >= count ? count : Station; // "off" sits after the last station
		dial = ((dial + direction) % (count + 1) + count + 1) % (count + 1);
		Station = dial == count ? Off : dial;
		StopAll();
		Static();
		Retune( 0.6f );
	}

	/// <summary>A burst of static while the dial turns.</summary>
	void Static()
	{
		StopHiss();
		var file = SoundFile.Load( VehicleSoundBanks.Path( 52, Random.Shared.Int( 0, 3 ) ) );
		if ( file is null ) return;
		var handle = Sound.PlayFile( file );
		if ( !handle.IsValid() ) return;
		handle.ListenLocal = true;
		handle.Volume = 0.5f;
		hiss = handle;
	}

	void StopHiss()
	{
		if ( hiss.IsValid() ) hiss.Stop();
		hiss = default;
	}

	/// <summary>The station's name at the top of the screen for a few seconds, like the game shows it.</summary>
	void DrawBanner()
	{
		if ( sinceBanner > 3 || Scene.Camera is not { } camera ) return;

		var text = CurrentStation()?.Name ?? "Radio Off";
		var alpha = Math.Clamp( (3 - sinceBanner) / 0.5f, 0, 1 );
		var size = Screen.Height * 0.045f;
		var rect = new Rect( 0, Screen.Height * 0.06f, Screen.Width, size * 1.5f );
		var tuning = retunePending;

		var color = (tuning ? new Color( 0.6f, 0.6f, 0.6f ) : new Color( 0.87f, 0.64f, 0.16f )).WithAlpha( alpha );

		// The HD HUD: a clean bold name with a soft shadow, sliding in from above.
		if ( !GtaHud.Classic )
		{
			var u = Screen.Height / 1000f;
			var drop = (1 - Math.Clamp( sinceBanner / 0.3f, 0, 1 )) * 14 * u;
			var gold = tuning ? new Color( 0.7f, 0.72f, 0.78f, alpha ) : new Color( 1f, 0.77f, 0.23f, alpha );
			HudKit.Draw( camera.Hud, HudKit.Text( text.ToUpperInvariant(), 38 * u, gold, weight: 800, outline: 2.5f * u, shadow: 3 * u, spacing: 3 * u ), new Vector2( Screen.Width / 2, 46 * u - drop ), TextFlag.CenterTop );
			return;
		}

		// In the game's own menu font where it's there (only capitals), like San Andreas.
		if ( GtaHudAssets.Get()?.Menu is { } font )
		{
			var s = Screen.Height / 448f;
			var upper = text.ToUpperInvariant();
			var height = 19 * s;
			var width = font.Measure( upper, height, 1.1f );
			font.Draw( camera.Hud, upper, new Vector2( (Screen.Width - width) / 2, 22 * s ), height, color, 1.1f, 1.5f * s, Color.Black.WithAlpha( 0.9f ) );
			return;
		}

		var shadow = new Rect( rect.Left + 2, rect.Top + 2, rect.Width, rect.Height );
		camera.Hud.DrawText( text, size, Color.Black.WithAlpha( alpha * 0.8f ), shadow, TextFlag.CenterTop );
		camera.Hud.DrawText( text, size, color, rect, TextFlag.CenterTop );
	}
}
