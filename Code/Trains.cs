namespace GtaSa;

/// <summary>
/// The railway: the game's trains running its main line (data/Paths/tracks.dat) round the whole state, stopping
/// at its six stations, and its tram round San Fierro. Each train is a locomotive and its carriages, moved along
/// the line (they push cars off the track and run down anyone standing on it). Get in a locomotive to drive it:
/// W to speed up, S to slow down and reverse.
/// </summary>
[Title( "GTA Trains" ), Category( "GTA San Andreas" ), Icon( "train" )]
public sealed class GtaTrains : Component
{
	[ConVar( "gtasa_trains", Saved = true, Help = "Run the game's trains and trams (0 turns them off)." )]
	public static bool Enabled { get; set; } = true;

	protected override void OnStart()
	{
		if ( Enabled && !IsProxy ) _ = Begin();
	}

	async Task Begin()
	{
		var mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		if ( mount is null ) return;

		var main = new GtaTrack( mount.Track( "tracks.dat" ) );
		var tram = new GtaTrack( mount.Track( "tracks3.dat" ) );
		Log.Info( $"[gtasa] Railway: main line {main.Length / GtaConvert.Scale / 1000:0.0} km, {main.Stations.Count} stations; tram {tram.Length / GtaConvert.Scale / 1000:0.0} km" );
		if ( main.Length <= 0 ) return;

		// A passenger train just short of Unity Station in Los Santos, and a freight train halfway round.
		var unity = main.Stations.Count > 2 ? main.Stations[2] : 0;
		await Spawn( main, unity - 300, ["streak", "streakc", "streakc"] );
		await Spawn( main, unity + main.Length * 0.5f, ["freight", "freibox", "freiflat", "freibox", "freiflat"] );
		if ( tram.Length > 0 ) await Spawn( tram, 0, ["tram"] );
	}

	async Task Spawn( GtaTrack track, float at, string[] cars )
	{
		var models = new List<Model>();
		foreach ( var car in cars )
		{
			var model = await ResourceLibrary.LoadAsync<Model>( GtaSaMount.ResourcePath( $"vehicles/{car}/rigged", ".vmdl" ) );
			if ( model is null || model.IsError ) model = await ResourceLibrary.LoadAsync<Model>( GtaSaMount.ResourcePath( $"vehicles/{car}/body", ".vmdl" ) );
			if ( model is null || model.IsError ) { Log.Warning( $"[gtasa] No train model {car}" ); return; }
			models.Add( model );
		}

		var go = new GameObject( GameObject, true, $"train {cars[0]}" );
		var train = go.AddComponent<GtaTrain>();
		train.Track = track;
		train.Distance = track.Wrap( at );
		train.Tram = cars[0] == "tram";
		for ( var i = 0; i < cars.Length; i++ ) train.AddCar( cars[i], models[i], i == 0 );
		if ( Networking.IsActive ) go.NetworkSpawn();
	}
}

/// <summary>A railway line: distance along it to position and heading.</summary>
public sealed class GtaTrack
{
	readonly Vector3[] points;
	readonly float[] along;
	public float Length { get; }
	public bool Loop { get; }
	public List<float> Stations { get; } = new();

	public GtaTrack( List<Vector4> source )
	{
		points = source.Select( p => GtaPopulation.ToWorld( new Vector3( p.x, p.y, p.z ) ) ).ToArray();
		along = new float[points.Length];
		if ( points.Length < 2 ) return;
		Loop = points[0].Distance( points[^1] ) < 60 * GtaConvert.Scale;
		for ( var i = 1; i < points.Length; i++ ) along[i] = along[i - 1] + points[i].Distance( points[i - 1] );
		Length = along[^1] + (Loop ? points[^1].Distance( points[0] ) : 0);
		for ( var i = 0; i < source.Count; i++ ) if ( source[i].w >= 1 ) Stations.Add( along[i] );
	}

	public float Wrap( float d ) => Loop ? ((d % Length) + Length) % Length : Math.Clamp( d, 0, Length );

	/// <summary>The point on the line at a distance along it.</summary>
	public Vector3 At( float d )
	{
		d = Wrap( d );
		var hi = Array.BinarySearch( along, d );
		if ( hi >= 0 ) return points[hi];
		hi = ~hi;
		if ( hi >= points.Length ) // the closing stretch of a loop
		{
			var rest = Length - along[^1];
			return Vector3.Lerp( points[^1], points[0], rest <= 0 ? 0 : (d - along[^1]) / rest );
		}
		var lo = hi - 1;
		var span = along[hi] - along[lo];
		return Vector3.Lerp( points[lo], points[hi], span <= 0 ? 0 : (d - along[lo]) / span );
	}

	/// <summary>The next station ahead (in the direction of travel), as a distance to it, or null.</summary>
	public float? ToNextStation( float d, int direction )
	{
		float? best = null;
		foreach ( var s in Stations )
		{
			var gap = direction > 0 ? s - d : d - s;
			if ( Loop ) gap = ((gap % Length) + Length) % Length;
			if ( gap < 0 ) continue;
			if ( best is null || gap < best ) best = gap;
		}
		return best;
	}
}

/// <summary>One train on its line: a locomotive and carriages, coupled nose to tail.</summary>
public sealed class GtaTrain : Component
{
	public GtaTrack Track { get; set; }
	[Sync( SyncFlags.FromHost )] public float Distance { get; set; }
	public bool Tram { get; set; }

	/// <summary>Metres a second along the line (negative is backwards).</summary>
	public float Speed { get; private set; }

	readonly List<(GameObject Car, float Offset, float Length, float Lift)> cars = new();
	float length;
	BaseChair cab;
	TimeUntil leaveStation;
	bool stopped;

	float Cruise => (Tram ? 12 : 24) * GtaConvert.Scale;
	const float Accel = 1.0f, Brake = 1.6f; // metres a second, each second

	public void AddCar( string name, Model model, bool locomotive )
	{
		var bounds = model.Bounds;
		var carLength = bounds.Size.x;
		var go = new GameObject( GameObject, true, name );
		if ( model.BoneCount > 0 )
		{
			var r = go.AddComponent<SkinnedModelRenderer>();
			r.Model = model;
		}
		else go.AddComponent<ModelRenderer>().Model = model;

		var collider = go.AddComponent<ModelCollider>();
		collider.Model = model;
		var body = go.AddComponent<Rigidbody>();
		body.MotionEnabled = false;
		go.Tags.Add( "train" );

		// Couplings: each car hangs behind the one before, a little gap between.
		var offset = cars.Count == 0 ? 0 : cars[^1].Offset - cars[^1].Length * 0.5f - carLength * 0.5f - 30;
		// The track is the top of the rails: the wheels sit on it.
		cars.Add( (go, offset, carLength, -bounds.Mins.z) );
		length = -offset + carLength;

		if ( locomotive )
		{
			// The cab: a seat up front, for anyone who wants to drive.
			var seatAt = new Vector3( bounds.Maxs.x - carLength * (Tram ? 0.12f : 0.18f), bounds.Center.y, bounds.Mins.z + bounds.Size.z * 0.3f );
			var seat = new GameObject( go, true, "cab" ) { LocalPosition = seatAt };
			// The cab has no inside to look out of: the driver watches from above and behind, as in the game.
			var eye = new GameObject( go, true, "eye" ) { LocalPosition = new Vector3( bounds.Mins.x - 380, 0, bounds.Maxs.z + 260 ) };
			var side = MathF.Max( bounds.Maxs.y, 40 ) + 50;
			var exitLeft = new GameObject( go, true, "exit_left" ) { LocalPosition = new Vector3( seatAt.x, side, bounds.Mins.z + 10 ) };
			var exitRight = new GameObject( go, true, "exit_right" ) { LocalPosition = new Vector3( seatAt.x, -side, bounds.Mins.z + 10 ) };
			cab = go.AddComponent<BaseChair>();
			cab.SeatPosition = seat;
			cab.EyePosition = eye;
			cab.ExitPoints = [exitLeft, exitRight];
			cab.TooltipTitle = "Drive";
			cab.TooltipIcon = "train";
			cab.AllowWeapons = false;
		}
	}

	protected override void OnFixedUpdate()
	{
		if ( Track is null || cars.Count == 0 ) return;
		if ( !IsProxy ) Drive();

		// Each car between the track under its front and back bogies.
		var visible = Scene.Camera is { } camera && cars.Any( c => c.Car.WorldPosition.Distance( camera.WorldPosition ) < 30000 );
		foreach ( var (car, offset, carLength, lift) in cars )
		{
			var centre = Distance + offset;
			var front = Track.At( centre + carLength * 0.35f );
			var back = Track.At( centre - carLength * 0.35f );
			var forward = (front - back).Normal;
			var mid = (front + back) * 0.5f + Vector3.Up * lift;
			car.WorldTransform = new Transform( mid, Rotation.LookAt( forward, Vector3.Up ) );
			foreach ( var r in car.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelf ) ) r.Enabled = visible;
		}
	}

	void Drive()
	{
		var driver = cab.IsValid() ? cab.GetOccupant() : null;
		if ( driver.IsValid() )
		{
			// The player at the controls: W for power, S to brake and then reverse.
			stopped = false;
			var input = Input.AnalogMove.x;
			var target = input > 0.1f ? Cruise * 1.3f : input < -0.1f ? -Cruise * 0.4f : Speed;
			var rate = (MathF.Sign( target - Speed ) == MathF.Sign( Speed ) ? Accel : Brake) * GtaConvert.Scale;
			Speed = MathX.Approach( Speed, target, rate * Time.Delta );
		}
		else
		{
			// Timetable: run at line speed and pull up at each station for a while.
			var dir = 1;
			if ( stopped )
			{
				Speed = 0;
				if ( leaveStation ) { stopped = false; Distance = Track.Wrap( Distance + 2 * GtaConvert.Scale ); }
			}
			else
			{
				var target = Cruise;
				if ( Track.Stations.Count > 0 && Track.ToNextStation( Distance, dir ) is { } gap )
				{
					// Room to stop: v = sqrt( 2 a d ).
					var stopping = MathF.Sqrt( 2 * Brake * GtaConvert.Scale * MathF.Max( 0, gap ) );
					target = MathF.Min( target, MathF.Max( stopping, 1.5f * GtaConvert.Scale ) );
					if ( gap < 1 * GtaConvert.Scale ) { stopped = true; leaveStation = Tram ? 8 : 15; Speed = 0; }
				}
				// Trams stop every so often along the street instead.
				if ( Tram && Track.Stations.Count == 0 && Random.Shared.Float() < Time.Delta / 60 ) { stopped = true; leaveStation = 8; }
				Speed = MathX.Approach( Speed, target, (target < Speed ? Brake : Accel) * GtaConvert.Scale * Time.Delta );
			}
		}

		if ( !Track.Loop && (Distance <= 0 && Speed < 0 || Distance >= Track.Length && Speed > 0) ) Speed = 0;
		Distance = Track.Wrap( Distance + Speed * Time.Delta );
		RunDown();
	}

	/// <summary>Anyone on the line in front of a moving train goes under it.</summary>
	void RunDown()
	{
		if ( MathF.Abs( Speed ) < 3 * GtaConvert.Scale ) return;
		var lead = Speed > 0 ? cars[0] : cars[^1];
		var nose = lead.Car.WorldPosition + lead.Car.WorldRotation.Forward * MathF.Sign( Speed ) * lead.Length * 0.5f;
		var driver = cab.IsValid() ? cab.GetOccupant() : null;
		foreach ( var victim in Scene.GetAllComponents<PlayerController>() )
		{
			if ( driver.IsValid() && victim.GameObject == driver.GameObject ) continue;
			if ( victim.WorldPosition.Distance( nose ) > 160 || MathF.Abs( victim.WorldPosition.z - nose.z ) > 200 ) continue;
			foreach ( var d in victim.GameObject.Components.GetAll<Component.IDamageable>() )
			{
				d.OnDamage( new DamageInfo( 1000, GameObject, null ) { Position = victim.WorldPosition } );
				break;
			}
		}
		foreach ( var ped in Scene.GetAllComponents<GtaPed>() )
		{
			if ( ped.WorldPosition.Distance( nose ) > 160 || MathF.Abs( ped.WorldPosition.z - nose.z ) > 200 ) continue;
			(ped as Component.IDamageable)?.OnDamage( new DamageInfo( 1000, GameObject, null ) { Position = ped.WorldPosition } );
		}
	}
}
