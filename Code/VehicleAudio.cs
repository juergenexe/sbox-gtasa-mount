using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// Which of San Andreas' general sound banks (audio/SFX/GENRL) each car uses. The game keeps this table in its
/// executable, so it's written out here by model name. Engines come in pairs: a deceleration bank (idle and
/// off-throttle loops) followed by an acceleration bank (a rev sweep through one gear, a cruise loop and a
/// throttle-off sound). Bank numbers are 0-based, as the mount numbers them.
/// </summary>
internal static class VehicleSoundBanks
{
	public const int Horns = 67;     // 1-9 car and truck horns, 10-11 sirens
	public const int Crashes = 32;  // the collisions bank: 20-28 are car impacts (colcar01 to colcar12)
	public const int Mechanical = 131; // 24-25 tyre squeal, 31-36 doors closing, 37 engine start

	static readonly Dictionary<string, int> Engines = Build( new()
	{
		[0] = "bravura cadrona elegy euros merit mesa nebula previon primo solair uranus zr350",
		[3] = "baggage tug",
		[9] = "bullet glendale glenshit oceanic tornado",
		[18] = "cabbie fortune intruder picador sunrise vincent willard yosemite",
		[25] = "bus coach dft30",
		[27] = "broadway hermes remingtn",
		[30] = "alpha buffalo hotrina hotrinb infernus",
		[38] = "blade buccanee clover sabre savanna stallion voodoo",
		[40] = "quad sanchez",
		[50] = "forklift",
		[54] = "kart mower",
		[56] = "caddy",
		[61] = "combine",
		[63] = "bloodra monster monstera monsterb",
		[68] = "bfinject hotknife hustler slamvan",
		[73] = "barracks duneride enforcer fbitruck flatbed swatvan trash",
		[76] = "benson cement dumper firetruk firela linerun packer rhino rdtrain petro",
		[79] = "admiral elegant emperor copcarla copcarsf copcarvg premier sentinel stafford stratum stretch sultan taxi",
		[81] = "dozer tractor walton",
		[85] = "blistac club esperant feltzer flash jester majestic tahoma",
		[87] = "bobcat greenwoo manana moonbeam peren regina romero sadler sadlshit tampa virgo washing",
		[91] = "fbiranch huntley landstal patriot rancher rnchlure copcarru sandking",
		[93] = "hotring phoenix windsor",
		[95] = "banshee cheetah comet supergt turismo",
		[119] = "sweeper",
		[122] = "bagboxa bagboxb tugstair farmtr1",
		[129] = "ambulan topfun boxburg burrito journey mule newsvan pony securica towtruck utility",
		[132] = "freeway",
		[134] = "boxville camper hotdog rumpo yankee",
	} );

	static readonly HashSet<string> Police = new( "copcarla copcarsf copcarvg copcarru enforcer fbiranch fbitruck swatvan".Split( ' ' ) );
	static readonly HashSet<string> Rescue = new( "ambulan firetruk firela".Split( ' ' ) );

	static Dictionary<string, int> Build( Dictionary<int, string> byBank )
	{
		var map = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (bank, models) in byBank )
			foreach ( var m in models.Split( ' ', StringSplitOptions.RemoveEmptyEntries ) )
				map[m] = bank;
		return map;
	}

	public static string Path( int bank, int index ) => GtaSaMount.ResourcePath( $"sounds/genrl/bank_{bank:000}/{index:00}", ".vsnd" );

	/// <summary>Fills in a car's sounds, or leaves it silent if the game has no GENRL package.</summary>
	public static void Configure( GtaVehicleAudio audio, SfxArchive sfx, string model, float mass )
	{
		var banks = sfx?.BanksIn( "GENRL" ).ToList();
		if ( banks is null || banks.Count <= Crashes ) return;

		if ( !Engines.TryGetValue( model, out var decel ) )
			decel = mass >= 5000 ? 76 : mass >= 2500 ? 129 : 79;

		// The deceleration bank has two sounds and the acceleration bank three; a few pairs are the other way round.
		var accel = decel + 1;
		if ( banks[decel].Sounds.Count > banks[accel].Sounds.Count ) (decel, accel) = (accel, decel);

		audio.Idle = Path( decel, 0 );
		audio.Coast = Path( decel, Math.Min( 1, banks[decel].Sounds.Count - 1 ) );
		audio.Sweep = Path( accel, 0 );
		audio.Cruise = Path( accel, Math.Min( 1, banks[accel].Sounds.Count - 1 ) );
		audio.ThrottleOff = banks[accel].Sounds.Count > 2 ? Path( accel, 2 ) : null;

		// Every model always gets the same horn; heavy trucks get the deep ones at the end.
		var hash = model.Aggregate( 17, ( h, c ) => h * 31 + char.ToLowerInvariant( c ) ) & 0x7fffffff;
		audio.Horn = Path( Horns, mass >= 5000 ? 8 + hash % 2 : 1 + hash % 7 );
		audio.Siren = Police.Contains( model ) ? Path( Horns, 10 ) : Rescue.Contains( model ) ? Path( Horns, 11 ) : null;

		audio.Skid = Path( Mechanical, 24 );
		audio.Start = Path( Mechanical, 37 );
		audio.Door = Path( Mechanical, 31 + hash % 6 );
		audio.LightCrashes = [Path( Crashes, 20 ), Path( Crashes, 21 ), Path( Crashes, 22 )];
		audio.HeavyCrashes = [Path( Crashes, 23 ), Path( Crashes, 24 ), Path( Crashes, 25 ), Path( Crashes, 26 ), Path( Crashes, 27 ), Path( Crashes, 28 )];
	}
}

/// <summary>
/// A San Andreas car's sounds: engine, horn (Attack1), siren on emergency vehicles (Attack2 toggles it), tyre squeal,
/// crashes, doors and the starter. Driven by the car's synced state, so everyone hears the same car.
/// Works with Sandbox's FourWheelVehicle and with <see cref="GtaVehicle"/>.
/// </summary>
[Hide]
public sealed class GtaVehicleAudio : Component, Component.ICollisionListener
{
	[Property] public string Idle { get; set; }
	[Property] public string Coast { get; set; }
	[Property] public string Sweep { get; set; }
	[Property] public string Cruise { get; set; }
	[Property] public string ThrottleOff { get; set; }
	[Property] public string Horn { get; set; }
	[Property] public string Siren { get; set; }
	[Property] public string Skid { get; set; }
	[Property] public string Start { get; set; }
	[Property] public string Door { get; set; }
	[Property] public List<string> LightCrashes { get; set; } = new();
	[Property] public List<string> HeavyCrashes { get; set; } = new();

	/// <summary>Top speed in inches per second, to scale the engine's pitch.</summary>
	[Property] public float MaxSpeed { get; set; } = 1500;

	/// <summary>How far away (inches) the car can be heard.</summary>
	[Property] public float Range { get; set; } = 3500;

	enum EngineState { Off, Idle, Accelerating, Cruising, Coasting, Reversing }

	readonly Loop engine = new(), horn = new(), siren = new(), skid = new();
	EngineState state;
	int lastGear;
	TimeSince sinceSweep;
	TimeUntil startSoundAt;
	bool startPending, wasEngineOn, sirenOn, hornDown, localHornDown;
	GameObject lastOccupant;

	/// <summary>The local player is driving this one: its sounds aren't occluded.</summary>
	internal bool Mine { get; private set; }

	/// <summary>Someone (or the traffic AI) has the engine running; the lights go by it.</summary>
	internal bool EngineOn { get; private set; }
	Vector3 lastPosition, velocity;
	TimeSince sinceCrash;

	Component sandboxCar;
	TypeDescription sandboxCarType;
	GtaVehicle ownCar;
	BaseChair seat;

	GtaCraft craft;

	protected override void OnStart()
	{
		sandboxCar = Components.GetAll().FirstOrDefault( c => c.GetType().Name == "FourWheelVehicle" );
		sandboxCarType = sandboxCar is null ? null : Game.TypeLibrary.GetType( sandboxCar.GetType() );
		ownCar = GetComponent<GtaVehicle>();
		craft = GetComponent<GtaCraft>();
		seat = GetComponentInChildren<BaseChair>( true, true );
		lastPosition = WorldPosition;
	}

	protected override void OnDisabled()
	{
		engine.Stop(); horn.Stop(); siren.Stop(); skid.Stop();
		state = EngineState.Off;
		wasEngineOn = false;
	}

	T Read<T>( string name, T fallback )
	{
		var value = sandboxCarType?.GetProperty( name )?.GetValue( sandboxCar );
		return value is T t ? t : fallback;
	}

	protected override void OnUpdate()
	{
		// Velocity from movement works the same for the host and for everyone else's copy of the car.
		if ( Time.Delta > 0 )
			velocity = Vector3.Lerp( velocity, (WorldPosition - lastPosition) / Time.Delta, MathF.Min( 1, Time.Delta * 10 ) );
		lastPosition = WorldPosition;

		var forwardSpeed = Vector3.Dot( velocity, WorldRotation.Forward );
		var speedFraction = Math.Clamp( MathF.Abs( forwardSpeed ) / MathF.Max( MaxSpeed, 1 ), 0, 1.2f );
		var occupant = seat.IsValid() ? seat.GetOccupant()?.GameObject ?? seat.GetOccupant<Sandbox.Npcs.BaseNpc>()?.GameObject : null;

		bool engineOn, throttle, reversing;
		int gear;
		float skidSpeed;
		if ( sandboxCar.IsValid() )
		{
			engineOn = Read( "IsEngineOn", false );
			throttle = Read( "ThrottleDown", false );
			reversing = Read( "Reversing", false );
			gear = Read( "Gear", 0 );
			// With nobody on the pedals the car brakes its wheels while traffic pushes it along, which it reports as a skid.
			skidSpeed = occupant.IsValid() ? Read( "SkidSpeed", 0f ) : MathF.Abs( Vector3.Dot( velocity, WorldRotation.Right ) );
		}
		else
		{
			engineOn = occupant.IsValid();
			var input = ownCar.IsValid() ? ownCar.Throttle : craft.IsValid() ? MathF.Max( craft.Throttle, craft.Engine ) : 0;
			reversing = input < -0.1f && forwardSpeed < 50;
			throttle = MathF.Abs( input ) > 0.1f;
			gear = (int)(speedFraction * 5);
			skidSpeed = MathF.Abs( Vector3.Dot( velocity, WorldRotation.Right ) );
		}

		// An AI driver (traffic) isn't in the seat as far as the car knows, but its engine is running all the same.
		if ( AiDriving && !occupant.IsValid() )
		{
			engineOn = true;
			throttle = MathF.Abs( forwardSpeed ) > 20;
			reversing = false;
			gear = (int)(speedFraction * 5);
		}
		if ( aiHorn && aiHornUntil ) { aiHorn = false; hornDown = false; }

		// Our own car: heard from the chase camera behind it, its sounds would be muffled by its own body.
		Mine = occupant.IsValid() && !occupant.IsProxy && occupant.GetComponent<PlayerController>() is not null;

		EngineOn = engineOn;
		UpdateDoorsAndStarter( occupant, engineOn );
		UpdateEngine( engineOn, throttle, reversing, gear, speedFraction );
		UpdateDriverInput( occupant );

		// Horns and sirens carry a long way.
		horn.Set( hornDown && engineOn ? Horn : null, this, reach: 2.5f );
		siren.Set( sirenOn && engineOn ? Siren : null, this, reach: 4 );

		foreach ( var loop in new[] { engine, horn, siren, skid } ) loop.Occlude( !Mine );

		var skidding = skidSpeed > 80 && MathF.Abs( forwardSpeed ) > 40;
		skid.Set( skidding ? Skid : null, this );
		skid.Shape( Math.Clamp( (skidSpeed - 80) / 400, 0.25f, 1 ), 0.9f + MathF.Min( skidSpeed, 600 ) / 3000 );
	}

	void UpdateDoorsAndStarter( GameObject occupant, bool engineOn )
	{
		if ( occupant != lastOccupant )
		{
			OneShot( Door, 0.8f );
			lastOccupant = occupant;
		}

		// The door shuts, then the starter turns over.
		if ( engineOn && !wasEngineOn ) { startPending = true; startSoundAt = 0.35f; }
		if ( !engineOn ) startPending = false;
		if ( startPending && startSoundAt )
		{
			OneShot( Start, 1 );
			startPending = false;
		}

		if ( !engineOn ) { hornDown = false; sirenOn = false; }
		wasEngineOn = engineOn;
	}

	void UpdateEngine( bool engineOn, bool throttle, bool reversing, int gear, float speedFraction )
	{
		var next = !engineOn ? EngineState.Off
			: throttle && reversing ? EngineState.Reversing
			: throttle ? (state == EngineState.Cruising && gear == lastGear ? EngineState.Cruising : EngineState.Accelerating)
			: speedFraction > 0.08f ? EngineState.Coasting
			: EngineState.Idle;

		// The sweep is one gear's worth of revving; a new gear starts it again, and holding a gear moves on to the cruise loop.
		if ( next == EngineState.Accelerating && state == EngineState.Accelerating && gear == lastGear && sinceSweep > 2.6f )
			next = EngineState.Cruising;

		var restartSweep = next == EngineState.Accelerating && (state != EngineState.Accelerating || gear != lastGear);
		if ( next == EngineState.Coasting && (state is EngineState.Accelerating or EngineState.Cruising) && speedFraction > 0.2f )
			OneShot( ThrottleOff, 0.9f );

		state = next;
		lastGear = gear;

		switch ( state )
		{
			case EngineState.Off:
				engine.Set( null, this );
				break;
			case EngineState.Idle:
				engine.Set( Idle, this );
				engine.Shape( 0.7f, 1 );
				break;
			case EngineState.Accelerating:
				if ( restartSweep ) { engine.Set( null, this, 0.05f ); sinceSweep = 0; }
				engine.Set( Sweep, this );
				engine.Shape( 1, 0.92f + MathF.Min( gear, 5 ) * 0.04f );
				break;
			case EngineState.Cruising:
				engine.Set( Cruise, this );
				engine.Shape( 1, 0.85f + speedFraction * 0.35f );
				break;
			case EngineState.Coasting:
				engine.Set( Coast, this );
				engine.Shape( 0.45f + speedFraction * 0.5f, 0.75f + speedFraction * 0.6f );
				break;
			case EngineState.Reversing:
				engine.Set( Coast, this );
				engine.Shape( 0.9f, 0.8f + speedFraction * 1.2f );
				break;
		}
	}

	/// <summary>The driver's own client reads the horn and siren keys and tells everyone.</summary>
	void UpdateDriverInput( GameObject occupant )
	{
		if ( !occupant.IsValid() || occupant.IsProxy ) return;
		if ( occupant.GetComponent<PlayerController>() is null ) return;

		var down = Input.Down( "attack1" );
		if ( down != localHornDown )
		{
			localHornDown = down;
			SetHorn( down );
		}

		if ( Siren is not null && Input.Pressed( "attack2" ) )
			SetSiren( !sirenOn );
	}

	[Rpc.Broadcast( NetFlags.Unreliable )] void SetHorn( bool down ) => hornDown = down;

	/// <summary>Set by an AI driver: the engine runs with nobody in the seat.</summary>
	[Sync] public bool AiDriving { get; set; }

	bool aiHorn;
	TimeUntil aiHornUntil;

	/// <summary>A blast of the horn from an AI driver, heard by everyone.</summary>
	[Rpc.Broadcast( NetFlags.Unreliable )]
	public void Honk( float seconds )
	{
		hornDown = true;
		aiHorn = true;
		aiHornUntil = seconds;
	}
	[Rpc.Broadcast] void SetSiren( bool on ) => sirenOn = on;

	/// <summary>Sirens on or off, for an AI driver (police chasing someone).</summary>
	public void SirenOn( bool on ) { if ( on != sirenOn ) SetSiren( on ); }

	void ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( !Networking.IsHost || sinceCrash < 0.2f ) return;

		var speed = MathF.Abs( collision.Contact.NormalSpeed );
		if ( speed < 90 ) return;

		sinceCrash = 0;
		Crash( speed, collision.Contact.Point );
	}

	[Rpc.Broadcast( NetFlags.HostOnly | NetFlags.Unreliable )]
	void Crash( float speed, Vector3 position )
	{
		var heavy = speed > 300;
		var list = heavy ? HeavyCrashes : LightCrashes;
		if ( list is null || list.Count == 0 ) return;

		var file = SoundFile.Load( Random.Shared.FromList( list ) );
		if ( file is null ) return;

		var handle = Sound.PlayFile( file );
		if ( !handle.IsValid() ) return;
		handle.Position = position;
		handle.Volume = Math.Clamp( speed / (heavy ? 700 : 300), 0.35f, 1 );
		handle.Pitch = Random.Shared.Float( 0.9f, 1.1f );
		handle.Distance = Range;
		handle.DistanceAttenuation = true;
		handle.OcclusionEnabled = !Mine;
	}

	void OneShot( string path, float volume )
	{
		if ( string.IsNullOrEmpty( path ) || SoundFile.Load( path ) is not { } file ) return;
		var handle = Sound.PlayFile( file );
		if ( !handle.IsValid() ) return;
		handle.Volume = volume;
		handle.Distance = Range;
		handle.DistanceAttenuation = true;
		handle.OcclusionEnabled = !Mine;
		handle.Parent = GameObject;
		handle.FollowParent = true;
	}

	/// <summary>One looping sound that follows the car, swapped with a short fade when it changes.</summary>
	sealed class Loop
	{
		SoundHandle handle;
		string playing;

		public void Set( string path, GtaVehicleAudio owner, float fade = 0.15f, float reach = 1 )
		{
			if ( path == playing && (path is null || handle.IsValid()) ) return;

			Stop( fade );
			playing = path;
			if ( string.IsNullOrEmpty( path ) || SoundFile.Load( path ) is not { } file ) return;

			handle = Sound.PlayFile( file );
			if ( !handle.IsValid() ) return;
			handle.Distance = owner.Range * reach;
			handle.DistanceAttenuation = true;
			handle.Parent = owner.GameObject;
			handle.FollowParent = true;
		}

		/// <summary>Occluded by walls and other cars, but not by the body of the car it belongs to.</summary>
		public void Occlude( bool occlude )
		{
			if ( handle.IsValid() && handle.OcclusionEnabled != occlude ) handle.OcclusionEnabled = occlude;
		}

		public void Shape( float volume, float pitch )
		{
			if ( !handle.IsValid() ) return;
			handle.Volume = volume;
			handle.Pitch = pitch;
		}

		public void Stop( float fade = 0.15f )
		{
			if ( handle.IsValid() ) handle.Stop( fade );
			handle = null;
			playing = null;
		}
	}
}
