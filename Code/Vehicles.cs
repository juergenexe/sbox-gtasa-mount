using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// data/handling.cfg: one line per handling id with the car's mass, top speed, acceleration, drive type,
/// brakes, steering and grip. Lines that start with a symbol (!, $, %, ^) are bikes, planes, boats and
/// anim groups and are skipped.
/// </summary>
public static class HandlingFile
{
	public sealed record Entry( string Id, float Mass, float TractionMultiplier, float MaxVelocity, float EngineAcceleration,
		char DriveType, float BrakeDeceleration, float SteeringLock, float CentreOfMassZ );

	public static Dictionary<string, Entry> Parse( string text )
	{
		var result = new Dictionary<string, Entry>( StringComparer.OrdinalIgnoreCase );
		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || !char.IsLetterOrDigit( line[0] ) ) continue;

			var p = line.Split( (char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries );
			if ( p.Length < 21 ) continue;

			result.TryAdd( p[0], new Entry( p[0], F( p[1] ), F( p[8] ), F( p[12] ), F( p[13] ),
				char.ToUpperInvariant( p[15][0] ), F( p[17] ), F( p[20] ), F( p[6] ) ) );
		}
		return result;

		static float F( string s ) =>
			float.TryParse( s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0;
	}
}

/// <summary>
/// A drivable GTA car: a rigidbody held up by four traced wheels (suspension, grip, drive and brakes), with
/// a <see cref="BaseChair"/> to sit in. Whoever sits in it steers it with the movement keys, Jump is the
/// handbrake. Tuning comes from the game's handling.cfg.
/// </summary>
[Title( "GTA Vehicle" ), Category( "Vehicles" ), Icon( "directions_car" )]
public sealed class GtaVehicle : Component
{
	/// <summary>Front left, front right, rear left, rear right. Each one's resting place is its hard point.</summary>
	[Property] public List<GameObject> Wheels { get; set; } = new();
	[Property] public BaseChair Seat { get; set; }

	[Property] public float FrontWheelRadius { get; set; } = 14;
	[Property] public float RearWheelRadius { get; set; } = 14;
	/// <summary>How far the wheels travel up and down from where they rest, inches.</summary>
	[Property] public float SuspensionTravel { get; set; } = 6;
	[Property] public float SuspensionDamping { get; set; } = 0.45f;

	/// <summary>Top speed, inches a second.</summary>
	[Property] public float MaxSpeed { get; set; } = 1800;
	/// <summary>Engine pull, inches a second squared.</summary>
	[Property] public float Acceleration { get; set; } = 300;
	[Property] public float BrakeDeceleration { get; set; } = 500;
	[Property] public float SteeringLock { get; set; } = 35;
	/// <summary>Tyre grip as a friction coefficient.</summary>
	[Property] public float Grip { get; set; } = 1.4f;
	/// <summary>F, R or 4: which wheels are driven.</summary>
	[Property] public string DriveType { get; set; } = "R";
	[Property] public float CentreOfMassHeight { get; set; } = 0;
	/// <summary>How much of a tyre's sideways slip it takes out each physics step, 0 to 1.</summary>
	[Property] public float LateralStiffness { get; set; } = 0.2f;

	[Sync( SyncFlags.FromHost )] public float Throttle { get; private set; }
	[Sync( SyncFlags.FromHost )] public float Steer { get; private set; }
	[Sync( SyncFlags.FromHost )] public bool Handbrake { get; private set; }
	[Sync( SyncFlags.FromHost )] public float SteerAngle { get; private set; }

	Rigidbody _body;
	Vector3[] _hardPoints;
	readonly float[] _spin = new float[4];
	(float Throttle, float Steer, bool Handbrake) _sent;
	TimeSince _sinceSent;

	float Radius( int wheel ) => wheel < 2 ? FrontWheelRadius : RearWheelRadius;
	bool Driven( int wheel ) => DriveType switch { "F" => wheel < 2, "4" => true, _ => wheel >= 2 };

	protected override void OnStart()
	{
		_body = GetComponent<Rigidbody>();
		_hardPoints = Wheels.Select( w => w.IsValid() ? w.LocalPosition : Vector3.Zero ).ToArray();

		if ( _body.IsValid() && _body.PhysicsBody is { } physics && CentreOfMassHeight != 0 )
		{
			physics.OverrideMassCenter = true;
			physics.LocalMassCenter = physics.LocalMassCenter.WithZ( CentreOfMassHeight );
		}
	}

	protected override void OnUpdate()
	{
		ReadDriverInput();
		PoseWheels();
	}

	/// <summary>The local driver reads their own keys and hands them to the host.</summary>
	void ReadDriverInput()
	{
		var driver = Seat.IsValid() ? Seat.GetOccupant() : null;
		if ( !driver.IsValid() || driver.IsProxy ) return;

		var input = (Throttle: Input.AnalogMove.x, Steer: Input.AnalogMove.y, Handbrake: Input.Down( "jump" ));
		if ( input == _sent && _sinceSent < 0.25f ) return;

		_sent = input;
		_sinceSent = 0;
		SendInput( input.Throttle, input.Steer, input.Handbrake );
	}

	[Rpc.Host]
	void SendInput( float throttle, float steer, bool handbrake )
	{
		var driver = Seat.IsValid() ? Seat.GetOccupant() : null;
		if ( !driver.IsValid() ) return;
		if ( Rpc.Caller is { } caller && driver.Network.Owner is { } owner && caller != owner ) return;

		Throttle = throttle.Clamp( -1, 1 );
		Steer = steer.Clamp( -1, 1 );
		Handbrake = handbrake;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || !_body.IsValid() || _hardPoints is null || _hardPoints.Length < 4 ) return;

		var driver = Seat.IsValid() ? Seat.GetOccupant() : null;
		if ( !driver.IsValid() )
		{
			Throttle = 0;
			Steer = 0;
			Handbrake = true;
		}

		var dt = Time.Delta;
		var mass = _body.PhysicsBody?.Mass ?? 1000;
		var gravity = MathF.Max( Scene.PhysicsWorld.Gravity.Length, 1 );
		var quarter = mass / 4;
		var rotation = WorldRotation;
		var up = rotation.Up;
		var forwardSpeed = Vector3.Dot( _body.Velocity, rotation.Forward );

		// Less lock the faster it goes, so it doesn't spin out on every tap.
		var speedFactor = (MathF.Abs( forwardSpeed ) / MathF.Max( MaxSpeed, 1 )).Clamp( 0, 1 );
		var targetSteer = Steer * SteeringLock * (1 - 0.65f * speedFactor);
		SteerAngle = SteerAngle.LerpTo( targetSteer, 1 - MathF.Exp( -8 * dt ) );

		var stiffness = quarter * gravity / MathF.Max( SuspensionTravel, 1 );
		var damping = 2 * MathF.Sqrt( stiffness * quarter ) * SuspensionDamping;
		var drivenCount = Enumerable.Range( 0, 4 ).Count( Driven );

		for ( var i = 0; i < 4; i++ )
		{
			if ( !Ground( i, out var hit, out var compression ) ) continue;

			var contact = hit.HitPosition;
			var pointVelocity = _body.GetVelocityAtPoint( contact );

			// Suspension
			var closing = -Vector3.Dot( pointVelocity, up );
			var load = MathF.Max( 0, stiffness * compression + damping * closing );
			_body.ApplyImpulseAt( contact, up * load * dt );

			// Tyre directions on the ground
			var steer = i < 2 ? Rotation.FromYaw( SteerAngle ) : Rotation.Identity;
			var wheelForward = (rotation * steer).Forward;
			wheelForward = (wheelForward - hit.Normal * Vector3.Dot( wheelForward, hit.Normal )).Normal;
			var wheelRight = Vector3.Cross( wheelForward, hit.Normal ).Normal;

			var rearSlide = Handbrake && i >= 2;
			var friction = Grip * (rearSlide ? 0.35f : 1f) * load;

			// Sideways grip takes out part of the slip each step, up to what the tyre can hold. Taking it all
			// out at once makes the four tyres fight each other and the car ploughs instead of turning.
			var slip = Vector3.Dot( pointVelocity, wheelRight );
			var lateral = -slip * quarter * LateralStiffness;

			// Engine, brakes and rolling resistance along the tyre.
			var along = Vector3.Dot( pointVelocity, wheelForward );
			var longitudinal = -along * quarter * 0.02f;
			var wantsReverse = Throttle < -0.1f && forwardSpeed < 60;
			var braking = Throttle < -0.1f && forwardSpeed > 60 || Throttle > 0.1f && forwardSpeed < -60;

			if ( Handbrake && i >= 2 )
				longitudinal = -along * quarter;
			else if ( braking )
				longitudinal = -MathF.Sign( along ) * MathF.Min( MathF.Abs( along ) * quarter, BrakeDeceleration * quarter * dt );
			else if ( Driven( i ) && MathF.Abs( Throttle ) > 0.05f )
			{
				var limit = wantsReverse ? MaxSpeed * 0.3f : MaxSpeed;
				if ( MathF.Abs( forwardSpeed ) < limit )
					longitudinal += Throttle * Acceleration * mass / MathF.Max( drivenCount, 1 ) * dt;
			}

			var tyre = wheelRight * lateral + wheelForward * longitudinal;
			var maxImpulse = friction * dt;
			if ( tyre.Length > maxImpulse ) tyre = tyre.Normal * maxImpulse;
			_body.ApplyImpulseAt( contact, tyre );
		}
	}

	/// <summary>Trace from above the wheel's hard point down past its lowest reach.</summary>
	bool Ground( int wheel, out SceneTraceResult hit, out float compression )
	{
		var up = WorldRotation.Up;
		var radius = Radius( wheel );
		var anchor = WorldTransform.PointToWorld( _hardPoints[wheel] ) + up * SuspensionTravel;
		var length = SuspensionTravel * 2 + radius;

		hit = Scene.Trace.Ray( anchor, anchor - up * length )
			.IgnoreGameObjectHierarchy( GameObject )
			.WithoutTags( "player", "playercontroller", "trigger", "debris" )
			.Run();

		compression = hit.Hit ? length - hit.Distance : 0;
		return hit.Hit && !hit.StartedSolid;
	}

	void PoseWheels()
	{
		if ( _hardPoints is null ) return;

		var forwardSpeed = _body.IsValid() ? Vector3.Dot( _body.Velocity, WorldRotation.Forward ) : 0;

		for ( var i = 0; i < Wheels.Count && i < 4; i++ )
		{
			var wheel = Wheels[i];
			if ( !wheel.IsValid() ) continue;

			var drop = SuspensionTravel;
			if ( Ground( i, out _, out var compression ) )
				drop = SuspensionTravel - compression;

			var radius = Radius( i );
			var locked = Handbrake && i >= 2;
			if ( !locked ) _spin[i] = (_spin[i] + forwardSpeed / MathF.Max( radius, 1 ) * Time.Delta * (180 / MathF.PI)) % 360;

			wheel.LocalPosition = _hardPoints[i] + Vector3.Down * drop.Clamp( -SuspensionTravel, SuspensionTravel );
			wheel.LocalRotation = (i < 2 ? Rotation.FromYaw( SteerAngle ) : Rotation.Identity) * Rotation.FromPitch( _spin[i] );
		}
	}
}

/// <summary>
/// entities/vehicles/gtasa_&lt;car&gt;.prefab. Inside Sandbox it's one of Sandbox's own cars: a FourWheelVehicle on the
/// rigged model, with its chase camera and a BaseChair to get in with Use. Elsewhere it falls back to
/// <see cref="GtaVehicle"/>. Either way the tuning comes from handling.cfg.
/// </summary>
internal sealed class VehiclePrefabLoader( string model, string title, ContentRef source, IdeFile.ModelDef def, HandlingFile.Entry handling ) : ResourceLoader<GtaSaMount>
{
	PrefabFile prefab;

	const float KmhToMph = 0.6214f;

	protected override async Task<object> LoadAsync()
	{
		DffFile dff;
		try { dff = DffFile.Parse( Host.Read( source ) ); }
		catch ( Exception e ) { Log.Warning( $"[gtasa] {Path}: {e.Message}" ); return null; }

		var corners = RiggedVehicleLoader.Corners.Select( c => RiggedVehicleLoader.Dummy( dff, c.Dummy ) ).ToArray();
		if ( corners.Any( c => c is null ) ) return null;

		// ped_frontseat is the passenger's: the driver sits mirrored across the car.
		var passenger = RiggedVehicleLoader.Dummy( dff, "ped_frontseat" ) ?? new Vector3( 0, -16, 10 );
		var driverSeat = passenger.WithY( MathF.Abs( passenger.y ) );

		var sandboxCar = Game.TypeLibrary.GetType( "FourWheelVehicle" );
		var modelPath = GtaSaMount.ResourcePath( sandboxCar is not null ? $"vehicles/{model}/rigged" : $"vehicles/{model}/body", ".vmdl" );
		var body = await Host.GetByPath( modelPath ).GetOrCreate() as Model;
		if ( body is null || body.IsError ) return null;

		var builder = new PrefabBuilder().WithName( Path )
			.WithMetadata( "Title", title )
			.WithMetadata( "Group", Host.Title )
			.WithMetadata( "PreviewModel", GtaSaMount.ResourcePath( $"vehicles/{model}", ".vmdl" ) );

		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;

			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			go.Tags.Add( "removable" );

			var seatObject = new GameObject( go, true, "driver_seat" ) { LocalPosition = driverSeat };
			var sit = new GameObject( seatObject, true, "sit" ) { LocalPosition = Vector3.Down * 16 + Vector3.Backward * 4 };
			var eye = new GameObject( seatObject, true, "eye" ) { LocalPosition = Vector3.Up * 24 + Vector3.Backward * 4 };
			var exitLeft = new GameObject( go, true, "exit_left" ) { LocalPosition = new Vector3( driverSeat.x, driverSeat.y + 50, driverSeat.z ) };
			var exitRight = new GameObject( go, true, "exit_right" ) { LocalPosition = new Vector3( driverSeat.x, -driverSeat.y - 50, driverSeat.z ) };

			if ( sandboxCar is not null )
				await BuildSandboxCar( go, sandboxCar, body, sit, eye, [exitLeft, exitRight] );
			else
				await BuildOwnCar( go, body, corners.Select( c => c.Value ).ToArray(), seatObject, sit, eye, [exitLeft, exitRight] );

			go.AddComponent<GtaCarPaint>().Model = model;
			var lights = go.AddComponent<GtaCarLights>();
			lights.HeadLamp = RiggedVehicleLoader.Dummy( dff, "headlights" ) ?? corners[0].Value.WithZ( corners[0].Value.z + 10 );
			lights.TailLamp = RiggedVehicleLoader.Dummy( dff, "taillights" ) ?? corners[2].Value.WithZ( corners[2].Value.z + 10 );
			var audio = go.AddComponent<GtaVehicleAudio>();
			if ( handling is not null )
				audio.MaxSpeed = MathF.Max( handling.MaxVelocity, 60 ) * (1000f / 3600f) * GtaConvert.Scale * 0.85f;
			VehicleSoundBanks.Configure( audio, Host.Sfx, model, handling?.Mass ?? 1500 );
			go.AddComponent<GtaRadio>();
		}

		return prefab = builder.Create();
	}

	BaseChair AddChair( GameObject on, GameObject sit, GameObject eye, GameObject[] exits )
	{
		var chair = on.AddComponent<BaseChair>();
		chair.SeatPosition = sit;
		chair.EyePosition = eye;
		chair.ExitPoints = exits;
		chair.TooltipTitle = "Drive";
		chair.TooltipIcon = "directions_car";
		chair.AllowWeapons = false; // Attack1 is the horn
		return chair;
	}

	Task BuildSandboxCar( GameObject go, TypeDescription carType, Model body, GameObject sit, GameObject eye, GameObject[] exits )
	{
		var renderer = go.AddComponent<SkinnedModelRenderer>();
		renderer.Model = body;
		renderer.CreateBoneObjects = true;

		var collider = go.AddComponent<ModelCollider>();
		collider.Model = body;
		// Sheet metal, not the default concrete: bullets spark and clang off it.
		collider.Surface = Surface.FindByName( "metal.sheet" );

		var rigidbody = go.AddComponent<Rigidbody>();
		rigidbody.EnhancedCcd = true;

		// Damage before the seat: a bullet goes to the first thing on the car that takes damage, and the seat takes
		// it too (passing it to whoever sits there), so with the seat first the car itself never felt a shot.
		go.AddComponent<GtaCarDamage>();
		var chair = AddChair( go, sit, eye, exits );

		var car = go.Components.Create( carType );
		Set( car, "Seat", chair );
		Set( car, "WheelObstacleCollisions", true );

		// Sandbox's cars surge forward on Shift for a few seconds; GTA's don't, so the boost is bound to nothing.
		if ( Get( car, "Boost" ) is { } boost )
		{
			Set( boost, "Action", "gtasa_no_boost" );
			Set( car, "Boost", boost );
		}

		var mass = handling?.Mass > 0 ? handling.Mass : 1500;
		var bodyParams = Get( car, "Body" );
		Set( bodyParams, "MassOverride", Math.Clamp( mass, 600, 4000 ) );
		Set( bodyParams, "MassCenterOverride", new Vector3( 0, 0, (handling?.CentreOfMassZ ?? 0) * GtaConvert.Scale ) );

		var engine = Get( car, "Engine" );
		if ( handling is not null )
		{
			Set( engine, "MaxSpeed", MathF.Max( handling.MaxVelocity, 60 ) * KmhToMph * 0.85f );
			Set( engine, "BoostMaxSpeed", MathF.Max( handling.MaxVelocity, 60 ) * KmhToMph );
			// handling.cfg acceleration times mass is the closest thing GTA has to engine power.
			Set( engine, "Horsepower", Math.Clamp( 120 + handling.EngineAcceleration * mass / 120, 120, 700 ) );
		}

		var (frontDrive, rearDrive) = (handling?.DriveType ?? 'R') switch
		{
			'F' => (1f, 0f),
			'4' => (0.4f, 0.6f),
			_ => (0f, 1f),
		};
		var grip = handling is null ? 1.337f : Math.Clamp( handling.TractionMultiplier, 0.5f, 1.2f ) * 1.6f;

		foreach ( var (name, front, drive) in new[] { ("FrontAxle", true, frontDrive), ("RearAxle", false, rearDrive) } )
		{
			var axle = Get( car, name );
			Set( axle, "WheelRadius", RiggedVehicleLoader.WheelRadius( def, front ) );
			Set( axle, "TyreWidth", RiggedVehicleLoader.WheelRadius( def, front ) * 0.6f );
			Set( axle, "TorqueFactor", drive );
			Set( axle, "Friction", grip );
			Set( axle, "SpringAdditionalLength", 5f );
			Set( axle, "MaximumCompression", 6f );
		}

		if ( Game.TypeLibrary.GetType( "VehicleCamera" ) is { } cameraType )
		{
			var camera = go.Components.Create( cameraType );
			Set( camera, "Height", 110f );
			Set( camera, "LookHeight", 60f );
			Set( camera, "Distance", 260f );
		}

		return Task.CompletedTask;
	}

	Task BuildOwnCar( GameObject go, Model body, Vector3[] corners, GameObject seatObject, GameObject sit, GameObject eye, GameObject[] exits )
	{
		go.AddComponent<ModelRenderer>().Model = body;
		var ownCollider = go.AddComponent<ModelCollider>();
		ownCollider.Model = body;
		ownCollider.Surface = Surface.FindByName( "metal.sheet" );
		var rigidbody = go.AddComponent<Rigidbody>();
		rigidbody.MassOverride = handling?.Mass > 0 ? handling.Mass : 1500;

		var wheel = Host.GetByPath( GtaSaMount.ResourcePath( $"vehicles/{model}/wheel", ".vmdl" ) )?.GetOrCreate().Result as Model;
		var frontRadius = RiggedVehicleLoader.WheelRadius( def, true );
		var rearRadius = RiggedVehicleLoader.WheelRadius( def, false );

		var wheels = new List<GameObject>();
		for ( var i = 0; i < 4; i++ )
		{
			var corner = new GameObject( go, true, $"wheel_{RiggedVehicleLoader.Corners[i].Corner}" ) { LocalPosition = corners[i] };
			wheels.Add( corner );
			if ( wheel is null || wheel.IsError ) continue;

			var radius = i < 2 ? frontRadius : rearRadius;
			var visual = new GameObject( corner, true, "tyre" ) { LocalScale = radius * 2 / MathF.Max( wheel.Bounds.Size.z, 1 ) };
			if ( RiggedVehicleLoader.Corners[i].Left ) visual.LocalRotation = Rotation.FromYaw( 180 );
			visual.AddComponent<ModelRenderer>().Model = wheel;
		}

		var vehicle = go.AddComponent<GtaVehicle>();
		vehicle.Wheels = wheels;
		vehicle.Seat = AddChair( seatObject, sit, eye, exits );
		vehicle.FrontWheelRadius = frontRadius;
		vehicle.RearWheelRadius = rearRadius;

		if ( handling is not null )
		{
			const float KmhToInches = 1000f / 3600f * GtaConvert.Scale;
			vehicle.MaxSpeed = MathF.Max( handling.MaxVelocity, 60 ) * KmhToInches * 0.85f;
			vehicle.Acceleration = MathF.Max( handling.EngineAcceleration, 5 ) * GtaConvert.Scale * 0.25f;
			vehicle.BrakeDeceleration = MathF.Max( handling.BrakeDeceleration, 4 ) * GtaConvert.Scale;
			vehicle.SteeringLock = handling.SteeringLock > 0 ? handling.SteeringLock : 35;
			vehicle.Grip = MathF.Max( handling.TractionMultiplier, 0.4f ) * 1.6f;
			vehicle.DriveType = handling.DriveType.ToString();
			vehicle.CentreOfMassHeight = handling.CentreOfMassZ * GtaConvert.Scale;
		}

		return Task.CompletedTask;
	}

	/// <summary>Sandbox's car types aren't visible to a mount at compile time, so their properties are set by name.</summary>
	static object Get( object target, string property ) =>
		target is null ? null : Game.TypeLibrary.GetType( target.GetType() )?.GetProperty( property )?.GetValue( target );

	static void Set( object target, string property, object value )
	{
		if ( target is null ) return;
		var prop = Game.TypeLibrary.GetType( target.GetType() )?.GetProperty( property );
		if ( prop is null ) { Log.Warning( $"[gtasa] {target.GetType().Name} has no {property}" ); return; }
		prop.SetValue( target, value );
	}

	protected override void Shutdown() => PrefabBuilder.Destroy( prefab );
}
