using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// Everything that drives that isn't a car: motorbikes and bicycles, boats, helicopters and planes. One rigid body
/// moved by forces, with the controls the game gives each kind, tuned from handling.cfg where it has numbers.
/// <list type="bullet">
/// <item>Bikes: W/S throttle and brake, A/D steer; they stay upright and lean into turns.</item>
/// <item>Boats: W/S throttle, A/D rudder; they float on the game's water.</item>
/// <item>Helicopters: Space/Ctrl climb and descend, W/S tip forward and back, A/D turn.</item>
/// <item>Planes: W/S throttle, Space/Ctrl pull up and push down, A/D bank and turn; they need speed to fly.</item>
/// </list>
/// </summary>
public sealed class GtaCraft : Component, Component.ICollisionListener
{
	public enum Kinds { Bike, Bmx, Boat, Heli, Plane }

	[Property] public Kinds Kind { get; set; }
	[Property] public BaseChair Seat { get; set; }
	/// <summary>How the rider sits (vehicles.ide's anim group: bikes, bmx, ...), for the rider's pose.</summary>
	[Property] public string RideStyle { get; set; }

	/// <summary>Where it touches the ground: wheels, skids or the hull's keel (local, at rest).</summary>
	[Property] public List<Vector3> Contacts { get; set; } = new();
	/// <summary>Points on the hull that float (boats; planes and helis bob if they come down in the sea).</summary>
	[Property] public List<Vector3> Floats { get; set; } = new();

	/// <summary>Top speed on its own power, inches a second.</summary>
	[Property] public float MaxSpeed { get; set; } = 1500;
	/// <summary>Engine pull, inches a second squared.</summary>
	[Property] public float Acceleration { get; set; } = 400;
	[Property] public float SteeringLock { get; set; } = 35;

	[Sync( SyncFlags.FromHost )] public float Throttle { get; private set; }
	[Sync( SyncFlags.FromHost )] public float Steer { get; private set; }
	[Sync( SyncFlags.FromHost )] public float Lift { get; private set; }
	/// <summary>How hard the engine is going, 0 to 1 (rotor speed for a heli, prop for a plane).</summary>
	[Sync( SyncFlags.FromHost )] public float Engine { get; private set; }

	const float SuspensionTravel = 8;

	Rigidbody body;
	(float Throttle, float Steer, float Lift) sent;
	TimeSince sinceSent;

	bool Flies => Kind is Kinds.Heli or Kinds.Plane;
	bool TwoWheels => Kind is Kinds.Bike or Kinds.Bmx;

	protected override void OnStart()
	{
		body = GetComponent<Rigidbody>();
	}

	protected override void OnUpdate() => ReadDriverInput();

	void ReadDriverInput()
	{
		var driver = Seat.IsValid() ? Seat.GetOccupant() : null;
		if ( !driver.IsValid() || driver.IsProxy ) return;

		var lift = (Input.Down( "jump" ) ? 1f : 0f) - (Input.Down( "duck" ) ? 1f : 0f);
		var input = (Throttle: Input.AnalogMove.x, Steer: Input.AnalogMove.y, Lift: lift);
		if ( input == sent && sinceSent < 0.25f ) return;

		sent = input;
		sinceSent = 0;
		SendInput( input.Throttle, input.Steer, input.Lift );
	}

	[Rpc.Host]
	void SendInput( float throttle, float steer, float lift )
	{
		var driver = Seat.IsValid() ? Seat.GetOccupant() : null;
		if ( !driver.IsValid() ) return;
		if ( Rpc.Caller is { } caller && driver.Network.Owner is { } owner && caller != owner ) return;

		Throttle = throttle.Clamp( -1, 1 );
		Steer = steer.Clamp( -1, 1 );
		Lift = lift.Clamp( -1, 1 );
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || !body.IsValid() || body.PhysicsBody is not { } physics ) return;

		var driven = Seat.IsValid() && Seat.GetOccupant().IsValid();
		if ( !driven ) { Throttle = 0; Steer = 0; Lift = 0; }

		// The engine winds up when someone's at the controls and down when they leave.
		// (A helicopter's rotor spins up to full and stays there while someone's at the controls; a plane's
		// engine follows its throttle, in Fly.)
		if ( Kind == Kinds.Heli ) Engine = Engine.LerpTo( driven ? 1 : 0, Time.Delta * 0.8f );
		else if ( Kind != Kinds.Plane ) Engine = Engine.LerpTo( driven ? MathF.Abs( Throttle ) : 0, Time.Delta * 3 );
		else if ( !driven ) Engine = Engine.LerpTo( 0, Time.Delta * 0.6f );

		var dt = Time.Delta;
		var mass = physics.Mass;
		var gravity = MathF.Max( Scene.PhysicsWorld.Gravity.Length, 1 );

		var grounded = Suspension( mass, gravity, dt, driven );
		var floating = Buoyancy( mass, gravity, dt );

		switch ( Kind )
		{
			case Kinds.Bike or Kinds.Bmx: Ride( grounded, dt ); break;
			case Kinds.Boat: Sail( floating, mass, dt ); break;
			case Kinds.Heli: Hover( mass, gravity, dt ); break;
			case Kinds.Plane: Fly( mass, gravity, dt, grounded ); break;
		}
	}

	// ------------------------------------------------------------------ ground

	/// <summary>Springs under each contact point, with grip sideways and rolling ahead. Returns how many touch.</summary>
	int Suspension( float mass, float gravity, float dt, bool driven )
	{
		if ( Contacts.Count == 0 ) return 0;
		var share = mass / Contacts.Count;
		var stiffness = share * gravity / SuspensionTravel * 1.4f;
		var damping = 2 * MathF.Sqrt( stiffness * share ) * 0.5f;
		var rotation = WorldRotation;
		var up = rotation.Up;
		var touching = 0;

		for ( var i = 0; i < Contacts.Count; i++ )
		{
			var anchor = WorldTransform.PointToWorld( Contacts[i] ) + up * SuspensionTravel;
			var length = SuspensionTravel * 2;
			var hit = Scene.Trace.Ray( anchor, anchor - up * length ).IgnoreGameObjectHierarchy( GameObject )
				.WithoutTags( "player", "playercontroller", "trigger", "debris", "water" ).Run();
			if ( !hit.Hit || hit.StartedSolid ) continue;
			touching++;

			var contact = hit.HitPosition;
			var pointVelocity = body.GetVelocityAtPoint( contact );
			var compression = length - hit.Distance;
			var load = MathF.Max( 0, stiffness * compression - damping * Vector3.Dot( pointVelocity, up ) );
			body.ApplyImpulseAt( contact, up * load * dt );

			// Everything rolls freely ahead and grips sideways. (A bike's steering is done in Ride: pushing and
			// braking along a turned front wheel slewed it round far faster than any bike turns.)
			var forward = rotation.Forward;
			forward = (forward - hit.Normal * Vector3.Dot( forward, hit.Normal )).Normal;
			var right = Vector3.Cross( forward, hit.Normal ).Normal;

			// Bikes grip sideways in Ride, as a whole: two thin tyres fighting each other spun them round like soap.
			var lateral = TwoWheels ? 0 : -Vector3.Dot( pointVelocity, right ) * share * 0.3f;
			var along = Vector3.Dot( pointVelocity, forward );
			var longitudinal = -along * share * (driven ? 0.004f : 0.03f);

			// Brakes: on two wheels, backing off the throttle past a stop; on planes and helis, no power to the wheels.
			if ( TwoWheels )
			{
				var braking = Throttle < -0.1f && along > 50;
				if ( braking ) longitudinal = -MathF.Sign( along ) * MathF.Min( MathF.Abs( along ) * share, 900 * share * dt );
				else if ( MathF.Abs( Throttle ) > 0.05f && MathF.Abs( along ) < (Throttle < 0 ? MaxSpeed * 0.2f : MaxSpeed) )
					longitudinal += Throttle * Acceleration * share * dt;
			}
			else if ( !driven )
			{
				longitudinal = -along * share * 0.2f; // parked
			}

			var tyre = right * lateral + forward * longitudinal;
			var max = 1.4f * load * dt;
			if ( tyre.Length > max ) tyre = tyre.Normal * max;
			body.ApplyImpulseAt( contact, tyre );
		}

		return touching;
	}

	float SpeedFraction => body.IsValid() ? (body.Velocity.Length / MathF.Max( MaxSpeed, 1 )).Clamp( 0, 1 ) : 0;

	/// <summary>Turn the body toward a rotation (as an angular velocity), the way a rider, pilot or autopilot would.</summary>
	void Steady( Rotation target, float strength, float dt )
	{
		// The turn from here to there as an axis and angle (the short way round).
		var delta = target * WorldRotation.Inverse;
		if ( delta.w < 0 ) delta = new Rotation( -delta.x, -delta.y, -delta.z, -delta.w );
		var half = MathF.Acos( Math.Clamp( delta.w, -1f, 1f ) );
		var sin = MathF.Sin( half );
		var axis = sin > 0.0001f ? new Vector3( delta.x, delta.y, delta.z ) / sin : Vector3.Zero;
		var wanted = axis * (2 * half) * strength;
		body.AngularVelocity = Vector3.Lerp( body.AngularVelocity, wanted, MathF.Min( 1, dt * strength ) );
	}

	// ------------------------------------------------------------------ bikes

	void Ride( int grounded, float dt )
	{
		// Upright, leaning into the turn the faster it goes, like a rider would; the yaw is the tyres' business.
		var lean = -Steer * 38 * Math.Clamp( body.Velocity.Length / GtaConvert.Scale / 8, 0, 1 );
		var heading = WorldRotation.Angles();
		var upright = Rotation.From( heading.pitch * (grounded > 0 ? 1 : 0.5f), heading.yaw, lean );
		if ( grounded == 0 )
		{
			var current = body.AngularVelocity;
			Steady( upright, 2, dt );
			body.AngularVelocity = body.AngularVelocity.WithZ( current.z );
			return;
		}

		// On its wheels it goes where it points, like the game's bikes: the sideways slide is gripped away, and
		// the bars turn it at a rate that tightens at walking pace and widens with speed (about 1.1 g at most).
		var velocity = body.Velocity;
		var spin = body.AngularVelocity;
		var flatForward = WorldRotation.Forward.WithZ( 0 ).Normal;
		var flatRight = WorldRotation.Right.WithZ( 0 ).Normal;
		var along = Vector3.Dot( velocity, flatForward );
		var side = Vector3.Dot( velocity, flatRight ) * MathF.Exp( -dt * 10 );
		velocity = flatForward * along + flatRight * side + Vector3.Up * velocity.z;
		var metres = MathF.Abs( along ) / GtaConvert.Scale;
		var turnRate = Steer * MathF.Min( 2.6f, 13 / MathF.Max( metres, 0.1f ) ) * Math.Clamp( metres / 1.0f, 0, 1 ) * MathF.Sign( along );
		spin = spin.WithZ( MathX.Lerp( spin.z, turnRate, MathF.Min( 1, dt * 12 ) ) );

		// The rider holds it up: two narrow contacts can't, and a torque on the body loses to the solver, so the
		// roll is eased toward the wanted lean directly (keeping the body's motion).
		WorldRotation = Rotation.Slerp( WorldRotation, Rotation.From( heading.pitch, heading.yaw, lean ), MathF.Min( 1, dt * 10 ) );
		var forward = WorldRotation.Forward;
		body.Velocity = velocity;
		body.AngularVelocity = spin - forward * Vector3.Dot( spin, forward );
	}

	// ------------------------------------------------------------------ water

	/// <summary>Floats push up where they're under the surface. Returns the share of them in the water.</summary>
	float Buoyancy( float mass, float gravity, float dt )
	{
		if ( Floats.Count == 0 ) return 0;
		var share = mass / Floats.Count;
		var wet = 0;
		foreach ( var local in Floats )
		{
			var at = WorldTransform.PointToWorld( local );
			if ( GtaWater.SurfaceAt( Scene, at ) is not { } surface || at.z >= surface ) continue;
			wet++;
			var depth = MathF.Min( surface - at.z, 40 );
			var velocity = body.GetVelocityAtPoint( at );
			// Enough to hold it with each float a third under, and the water slows anything moving through it.
			var push = share * gravity * (depth / 14) - velocity.z * share * 1.5f;
			body.ApplyImpulseAt( at, Vector3.Up * MathF.Max( 0, push ) * dt );
			body.ApplyImpulseAt( at, -velocity.WithZ( 0 ) * share * 0.15f * dt );
		}
		return wet / (float)Floats.Count;
	}

	float waterSpeed;

	/// <summary>A boat that runs into something loses most of its way.</summary>
	void Component.ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( Kind != Kinds.Boat || collision.Other.GameObject?.Tags.Has( "water" ) == true ) return;
		var into = -Vector3.Dot( collision.Contact.Normal, WorldRotation.Forward );
		if ( into > 0.3f ) waterSpeed *= 1 - into * 0.8f;
	}

	void Sail( float floating, float mass, float dt )
	{
		if ( floating <= 0 ) { waterSpeed = Vector3.Dot( body.Velocity, WorldRotation.Forward ); return; }
		var forward = WorldRotation.Forward.WithZ( 0 ).Normal;
		var right = WorldRotation.Right.WithZ( 0 ).Normal;
		var velocity = body.Velocity;
		var speed = Vector3.Dot( velocity, forward );

		// The engine's water volumes drag bodies in them by an amount that depends on the hull, so some boats
		// crawled and others ran away. The boat keeps its own speed through the water instead (thrust against a
		// drag that tops out at its top speed) and that's what it moves at; bumping into things still slows it.
		var top = Throttle < 0 ? MaxSpeed * 0.3f : MaxSpeed;
		// Strong off the line, easing off as the hull nears its top speed.
		var thrust = Throttle * Acceleration * 2.2f;
		var fraction = waterSpeed / MathF.Max( top, 1 );
		var drag = MathF.Sign( waterSpeed ) * fraction * fraction * Acceleration * 2.2f;
		waterSpeed += (thrust - drag) * dt * floating;
		if ( MathF.Abs( Throttle ) <= 0.05f ) waterSpeed = waterSpeed.LerpTo( 0, dt * 0.3f * floating );

		// The hull won't slide sideways much; up and down is the water's business.
		var sideways = Vector3.Dot( velocity, right ) * (1 - MathF.Min( 1, dt * 4 * floating ));
		body.Velocity = forward * waterSpeed + right * sideways + Vector3.Up * velocity.z;
		speed = waterSpeed;

		// The rudder turns it, more the faster it goes (and backwards when reversing).
		// A (positive steer) turns left, as the cars do.
		var yawRate = Steer * 1.6f * Math.Clamp( speed / 400, -1f, 1f );
		body.AngularVelocity = body.AngularVelocity.WithZ( body.AngularVelocity.z.LerpTo( yawRate, dt * 3 ) );

		// The bow rises at speed, and the hull settles level otherwise.
		var heading = WorldRotation.Angles();
		var trim = Rotation.From( -6 * SpeedFraction, heading.yaw, -Steer * 8 * SpeedFraction );
		// Eased there directly: the tall ones (the Marquis' mast) would roll over against a torque.
		var moving = body.Velocity;
		var spin = body.AngularVelocity.z;
		WorldRotation = Rotation.Slerp( WorldRotation, trim, MathF.Min( 1, dt * 3 * floating ) );
		body.Velocity = moving;
		body.AngularVelocity = Vector3.Up * spin;
	}

	// ------------------------------------------------------------------ air

	void Hover( float mass, float gravity, float dt )
	{
		if ( Engine < 0.05f ) return;

		// Lift along the rotor's axis holds it up; Space climbs and Ctrl comes down at a steady rate (9 m/s up,
		// 5 m/s down), so a landing is a landing and not a drop.
		var power = Engine.Clamp( 0, 1 );
		var velocity = body.Velocity;
		var climb = (Lift > 0 ? Lift * 9 : Lift * 5) * GtaConvert.Scale;
		body.ApplyForce( WorldRotation.Up * mass * gravity * power );
		body.ApplyForce( Vector3.Up * (climb - velocity.z) * mass * 2f * power );

		// Air resistance, so it drifts to a stop rather than sliding forever.
		body.ApplyForce( -velocity.WithZ( 0 ) * mass * 0.25f * power );

		// Tip forward (W) or back (S) to fly that way; A and D turn it left and right, banking a little.
		var heading = WorldRotation.Angles();
		var target = Rotation.From( Throttle * 30, heading.yaw, -Steer * 15 );
		Steady( target, 5 * power, dt );
		body.AngularVelocity = body.AngularVelocity.WithZ( body.AngularVelocity.z.LerpTo( Steer * 1.3f * power, dt * 5 ) );
	}

	void Fly( float mass, float gravity, float dt, int grounded )
	{
		var rotation = WorldRotation;
		var forward = rotation.Forward;
		var up = rotation.Up;
		var right = rotation.Right;
		var velocity = body.Velocity;
		var airspeed = Vector3.Dot( velocity, forward );

		// W opens the throttle and S closes it (it stays where you leave it); on the ground S also brakes.
		power = (power + Throttle * dt * (Throttle > 0 ? 0.5f : 0.8f)).Clamp( 0, 1 );
		Engine = MathF.Max( Engine.LerpTo( power, dt ), power * 0.9f );
		body.ApplyForce( forward * power * Acceleration * mass );
		// Drag sized so full throttle levels off at the plane's top speed.
		body.ApplyForce( -velocity * mass * Acceleration / MathF.Max( MaxSpeed, 1 ) );
		if ( grounded > 0 && Throttle < -0.1f ) body.ApplyForce( -forward * MathF.Sign( airspeed ) * MathF.Min( MathF.Abs( airspeed ) * 2, 600 ) * mass );

		// How well the wings fly: nothing at a standstill, fully from take-off speed.
		var takeOff = MaxSpeed * 0.4f;
		var flying = (airspeed / takeOff).Clamp( 0, 1.3f );
		var authority = MathF.Min( 1, flying );

		// Lift holds the weight once it's fast enough (below that it sinks and the nose drops: a stall).
		body.ApplyForce( up * MathF.Min( flying * flying, 1.05f ) * mass * gravity );

		// The air turns the motion to follow the nose: sideways and up-and-down slip become forward speed. This
		// is what makes it fly where it points instead of sliding along like a brick.
		var slipRight = Vector3.Dot( velocity, right );
		var slipUp = Vector3.Dot( velocity, up );
		var bite = 2.5f * authority;
		body.ApplyForce( (-right * slipRight - up * slipUp) * mass * bite );
		body.ApplyForce( forward * (MathF.Abs( slipRight ) + MathF.Abs( slipUp )) * mass * bite * 0.6f );

		// Controls work through the airflow. Space pulls the nose up, Ctrl pushes it down; A and D roll
		// left and right. Banked, it turns that way.
		var local = rotation.Inverse * body.AngularVelocity;
		var pitchRate = -Lift * 0.8f * authority;
		var rollRate = -Steer * 2.2f * authority;
		var bank = rotation.Angles().roll;
		var yawRate = -bank / 45 * 0.7f * authority;

		// Hands off: it rolls back toward level and the nose settles, like the game's planes.
		if ( MathF.Abs( Steer ) < 0.1f ) rollRate += -bank / 45 * 0.8f * authority;
		if ( MathF.Abs( Lift ) < 0.1f ) pitchRate -= rotation.Angles().pitch / 45 * 0.5f * authority;
		// Too slow to fly: the nose drops.
		if ( grounded == 0 && flying < 0.6f ) pitchRate += (0.6f - flying) * 1.2f;

		if ( grounded > 0 ) { rollRate = -bank / 20; yawRate = Steer * 0.8f * MathF.Min( 1, MathF.Abs( airspeed ) / 200 ); pitchRate = MathF.Max( pitchRate, -0.4f * authority ); }
		var wanted = new Vector3( rollRate, pitchRate, yawRate );
		local = Vector3.Lerp( local, wanted, MathF.Min( 1, dt * 5 ) );
		body.AngularVelocity = rotation * local;
	}

	float power;
}

/// <summary>
/// entities/vehicles/gtasa_&lt;model&gt;.prefab for what isn't a car: the body with its own collision, a seat, a chase
/// camera, the engine's sounds and a <see cref="GtaCraft"/> to drive it.
/// </summary>
internal sealed class CraftPrefabLoader( string model, string title, ContentRef source, IdeFile.ModelDef def, HandlingFile.Entry handling ) : ResourceLoader<GtaSaMount>
{
	PrefabFile prefab;

	GtaCraft.Kinds Kind => def.VehicleType switch
	{
		"bike" => GtaCraft.Kinds.Bike,
		"bmx" => GtaCraft.Kinds.Bmx,
		"boat" => GtaCraft.Kinds.Boat,
		"heli" => GtaCraft.Kinds.Heli,
		_ => GtaCraft.Kinds.Plane,
	};

	protected override async Task<object> LoadAsync()
	{
		DffFile dff;
		try { dff = DffFile.Parse( Host.Read( source ) ); }
		catch ( Exception e ) { Log.Warning( $"[gtasa] {Path}: {e.Message}" ); return null; }

		var modelPath = GtaSaMount.ResourcePath( $"vehicles/{model}/body", ".vmdl" );
		var body = await Host.GetByPath( modelPath ).GetOrCreate() as Model;
		if ( body is null || body.IsError ) return null;

		Vector3? Dummy( string name ) => RiggedVehicleLoader.Dummy( dff, name );
		var bounds = body.Bounds;
		var kind = Kind;

		// Rotors and propellers (loaded first: nothing is awaited while the prefab is being built).
		var spinners = new List<(string Frame, Vector3 Hub, Model Model)>();
		foreach ( var frame in kind is GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx ? Spinners.BikeWheels : Spinners.Frames )
		{
			if ( Dummy( frame ) is not { } hub ) continue;
			// Only aircraft and bikes have these models registered; a boat's propeller frame has none.
			if ( Host.GetByPath( GtaSaMount.ResourcePath( $"vehicles/{model}/{frame}", ".vmdl" ) ) is not { } loader ) continue;
			if ( await loader.GetOrCreate() is Model m && !m.IsError )
				spinners.Add( (frame, hub, m) );
		}
		// A bike stands on its wheels, which aren't in the body model any more.
		foreach ( var (frame, hub, m) in spinners )
			if ( frame.StartsWith( "wheel" ) ) bounds = bounds.AddBBox( m.Bounds + hub );

		var builder = new PrefabBuilder().WithName( Path )
			.WithMetadata( "Title", title )
			.WithMetadata( "Group", Host.Title )
			.WithMetadata( "PreviewModel", modelPath );

		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;

			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			go.Tags.Add( "removable" );

			go.AddComponent<ModelRenderer>().Model = body;
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = body;
			collider.Surface = Surface.FindByName( "metal.sheet" );

			var rigidbody = go.AddComponent<Rigidbody>();
			rigidbody.MassOverride = Math.Clamp( handling?.Mass > 0 ? handling.Mass : 1000, 60, 20000 );
			rigidbody.EnhancedCcd = true;
			rigidbody.LinearDamping = 0.05f;
			rigidbody.AngularDamping = kind is GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx ? 2 : 1;

			// The seat: on the rider's or pilot's spot, and you get off to the side.
			var seatAt = Dummy( "ped_frontseat" ) ?? new Vector3( 0, 0, bounds.Center.z );
			if ( kind is not (GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx) ) seatAt = seatAt.WithY( MathF.Abs( seatAt.y ) );
			var seatObject = new GameObject( go, true, "driver_seat" ) { LocalPosition = seatAt };
			var sit = new GameObject( seatObject, true, "sit" ) { LocalPosition = Vector3.Down * 16 };
			var eye = new GameObject( seatObject, true, "eye" ) { LocalPosition = Vector3.Up * 26 };
			var side = MathF.Max( bounds.Maxs.y, 30 ) + 40;
			var exitLeft = new GameObject( go, true, "exit_left" ) { LocalPosition = new Vector3( seatAt.x, side, seatAt.z ) };
			var exitRight = new GameObject( go, true, "exit_right" ) { LocalPosition = new Vector3( seatAt.x, -side, seatAt.z ) };

			// On the craft itself, like the cars: looking at the craft and pressing use finds the seat there.
			var chair = go.AddComponent<BaseChair>();
			chair.SeatPosition = sit;
			chair.EyePosition = eye;
			chair.ExitPoints = [exitLeft, exitRight];
			chair.TooltipTitle = kind switch { GtaCraft.Kinds.Heli or GtaCraft.Kinds.Plane => "Fly", GtaCraft.Kinds.Boat => "Steer", _ => "Ride" };
			chair.TooltipIcon = kind switch { GtaCraft.Kinds.Heli or GtaCraft.Kinds.Plane => "flight", GtaCraft.Kinds.Boat => "directions_boat", _ => "two_wheeler" };
			chair.AllowWeapons = false;

			// Rotors and propellers, each on its own so it can turn.
			foreach ( var (frame, hub, spinnerModel) in spinners )
			{
				var spinner = new GameObject( go, true, frame ) { LocalPosition = hub };
				spinner.AddComponent<ModelRenderer>().Model = spinnerModel;
				var turn = spinner.AddComponent<GtaSpinner>();
				// Main rotors turn about the up axis, tail rotors about the sideways one, propellers about the forward one;
				// a bike's wheels roll along the road.
				turn.Axis = frame.Contains( "rotor2" ) || frame.StartsWith( "wheel" ) ? Vector3.Right : frame.Contains( "rotor" ) ? Vector3.Up : Vector3.Forward;
				turn.Blur = frame.StartsWith( "moving" );
				if ( frame.StartsWith( "wheel" ) ) turn.RollRadius = MathF.Max( spinnerModel.Bounds.Size.z / 2, 4 );
			}

			var craft = go.AddComponent<GtaCraft>();
			craft.Kind = kind;
			craft.Seat = chair;
			craft.RideStyle = def.AnimGroup;
			craft.Contacts = Contacts( kind, Dummy, bounds );
			craft.Floats = Floats( kind, bounds );

			const float KmhToInches = 1000f / 3600f * GtaConvert.Scale;
			var top = handling?.MaxVelocity > 0 ? handling.MaxVelocity : 160;
			craft.MaxSpeed = top * KmhToInches * 0.85f;
			craft.Acceleration = kind switch
			{
				GtaCraft.Kinds.Plane => 14 * GtaConvert.Scale,
				GtaCraft.Kinds.Bmx => 3 * GtaConvert.Scale,
				// Boats' figures are on a smaller scale than the road vehicles' (the Speeder's is 2.5).
				GtaCraft.Kinds.Boat => MathF.Max( handling?.EngineAcceleration ?? 2, 1.4f ) * GtaConvert.Scale * 2.5f,
				_ => MathF.Max( handling?.EngineAcceleration ?? 8, 4 ) * GtaConvert.Scale * 0.3f,
			};
			craft.SteeringLock = handling?.SteeringLock > 0 ? handling.SteeringLock : 35;

			if ( Game.TypeLibrary.GetType( "VehicleCamera" ) is { } cameraType )
			{
				var camera = go.Components.Create( cameraType );
				var size = bounds.Size.Length;
				Set( camera, "Height", MathF.Max( 90f, size * 0.35f ) );
				Set( camera, "LookHeight", 50f );
				Set( camera, "Distance", MathF.Max( 200f, size * 1.1f ) );
			}

			go.AddComponent<GtaCraftDamage>();
			// Pedal bikes have no engine.
			if ( kind != GtaCraft.Kinds.Bmx )
			{
				var audio = go.AddComponent<GtaVehicleAudio>();
				audio.MaxSpeed = craft.MaxSpeed;
				VehicleSoundBanks.Configure( audio, Host.Sfx, model, handling?.Mass ?? 1000 );
			}
		}

		return prefab = builder.Create();
	}

	/// <summary>Wheels for bikes (two pairs a hand's width apart, so it can stand), wheels or skids for aircraft.</summary>
	static List<Vector3> Contacts( GtaCraft.Kinds kind, Func<string, Vector3?> dummy, BBox bounds )
	{
		var low = bounds.Mins.z;
		switch ( kind )
		{
			case GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx:
			{
				// Bike wheels are part of the body; their frames say where they are.
				var front = new Vector3( bounds.Maxs.x * 0.75f, 0, low + 2 );
				var rear = new Vector3( bounds.Mins.x * 0.75f, 0, low + 2 );
				return [front.WithY( 5 ), front.WithY( -5 ), rear.WithY( 5 ), rear.WithY( -5 )];
			}

			case GtaCraft.Kinds.Boat:
				return [];

			default:
			{
				var wheels = new[] { "wheel_lf_dummy", "wheel_rf_dummy", "wheel_lb_dummy", "wheel_rb_dummy" }
					.Select( dummy ).Where( w => w is not null ).Select( w => w.Value ).Distinct().ToList();
				if ( wheels.Count >= 3 ) return wheels;
				// No wheel frames: the four corners of the underside.
				return
				[
					new Vector3( bounds.Maxs.x * 0.6f, bounds.Maxs.y * 0.6f, low ), new Vector3( bounds.Maxs.x * 0.6f, bounds.Mins.y * 0.6f, low ),
					new Vector3( bounds.Mins.x * 0.6f, bounds.Maxs.y * 0.6f, low ), new Vector3( bounds.Mins.x * 0.6f, bounds.Mins.y * 0.6f, low ),
				];
			}
		}
	}

	/// <summary>A ring of points round the bottom of the hull (boats), or the underside (anything that lands in the sea).</summary>
	static List<Vector3> Floats( GtaCraft.Kinds kind, BBox bounds )
	{
		// Low in the hull (a mast or a cabin roof shouldn't lift the waterline).
		var z = bounds.Mins.z + MathF.Min( bounds.Size.z * (kind == GtaCraft.Kinds.Boat ? 0.25f : 0.2f), 60 );
		var points = new List<Vector3>();
		foreach ( var fx in new[] { 0.7f, 0.2f, -0.3f, -0.8f } )
			foreach ( var fy in new[] { 0.6f, -0.6f } )
			{
				var x = fx > 0 ? bounds.Maxs.x * fx : bounds.Mins.x * -fx;
				var y = fy > 0 ? bounds.Maxs.y * fy : bounds.Mins.y * -fy;
				points.Add( new Vector3( x, y, z ) );
			}
		return points;
	}

	static void Set( object target, string property, object value )
	{
		if ( target is null ) return;
		Game.TypeLibrary.GetType( target.GetType() )?.GetProperty( property )?.SetValue( target, value );
	}

	protected override void Shutdown() => PrefabBuilder.Destroy( prefab );
}

/// <summary>
/// Damage for bikes, boats and aircraft, the game's way: hits and crashes wear the health down, it smokes, then
/// burns, then blows up. Aircraft are fragile: flying into the ground or a building wrecks them.
/// </summary>
public sealed class GtaCraftDamage : Component, Component.IDamageable, Component.ICollisionListener
{
	const float MaxHealth = 1000, SmokeBelow = 650, FireBelow = 250, BurnPerSecond = 22;

	[Sync( SyncFlags.FromHost )] public float Health { get; private set; } = MaxHealth;
	[Sync( SyncFlags.FromHost )] public bool Wrecked { get; private set; }

	GtaCraft craft;
	TimeSince sinceStart, sinceWrecked;
	bool shownWreck;
	GameObject smoke, fire;

	protected override void OnStart()
	{
		craft = GetComponent<GtaCraft>();
		sinceStart = 0;
	}

	bool Flies => craft.IsValid() && craft.Kind is GtaCraft.Kinds.Heli or GtaCraft.Kinds.Plane;

	void IDamageable.OnDamage( in DamageInfo damage )
	{
		if ( IsProxy || Wrecked ) return;
		var blast = damage.Tags.Has( "explosion" ) || damage.Tags.Has( "blast" );
		Hurt( damage.Damage * (blast ? 10 : 2) );
	}

	void ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( IsProxy || Wrecked || sinceStart < 3 ) return;
		if ( collision.Other.GameObject?.Tags.Has( "water" ) == true ) return;

		var normal = collision.Contact.Normal;
		var speed = MathF.Abs( collision.Contact.NormalSpeed ) / GtaConvert.Scale; // metres a second into the surface

		if ( Flies )
		{
			// Touching down gently on the wheels is landing; anything harder, or not on the wheels, is a crash.
			var level = WorldRotation.Up.z > 0.8f && MathF.Abs( normal.z ) > 0.7f;
			var limit = level ? 6f : 3f;
			if ( speed < limit ) return;
			Hurt( (speed - limit) * (speed - limit) * (level ? 8 : 25) );
			return;
		}

		// Bikes and boats: the road under them isn't a crash; walls and cars are.
		if ( MathF.Abs( normal.z ) > 0.7f || speed < 7 ) return;
		Hurt( (speed - 7) * (speed - 7) * 1.5f );
	}

	void Hurt( float amount )
	{
		if ( amount <= 0 ) return;
		Health = MathF.Max( 0, Health - amount );
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || Wrecked ) return;
		// A helicopter on its side or upside down has its rotor in the ground.
		if ( craft.IsValid() && craft.Kind == GtaCraft.Kinds.Heli && WorldRotation.Up.z < 0.3f && sinceStart > 3 && Scene.Trace.Ray( WorldPosition, WorldPosition - Vector3.Up * 150 ).IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "water", "trigger", "debris" ).Run().Hit )
			Health = 0;
		if ( Health < FireBelow ) Health = MathF.Max( 0, Health - BurnPerSecond * Time.Delta * (Flies ? 3 : 1) );
		if ( Health <= 0 ) Explode();
	}

	void Explode()
	{
		Wrecked = true;
		sinceWrecked = 0;

		// Whoever's aboard comes off, then the blast does the rest.
		if ( craft.IsValid() ) GtaCarDamage.KillRider( craft.Seat, GameObject );

		var blast = GameObject.Clone( "/prefabs/engine/explosion_med.prefab", new Transform( WorldPosition + Vector3.Up * 30 ) );
		if ( blast.IsValid() && Networking.IsActive ) blast.NetworkSpawn();

		if ( GetComponent<Rigidbody>() is { } body )
			body.ApplyImpulse( Vector3.Up * body.Mass * 250 + Vector3.Random.WithZ( 0 ) * body.Mass * 60 );

		if ( craft.IsValid() ) craft.Enabled = false;
		if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.Enabled = false;
		if ( craft?.Seat is { } seat ) seat.Enabled = false;
	}

	protected override void OnUpdate()
	{
		if ( Wrecked && !shownWreck )
		{
			shownWreck = true;
			if ( GetComponent<ModelRenderer>() is { } renderer )
			{
				var materials = renderer.Materials;
				for ( var i = 0; i < materials.Count; i++ )
				{
					if ( materials.GetOriginal( i ) is not { } material ) continue;
					var burnt = material.CreateCopy();
					burnt.Set( "g_vGtaTint", new Vector4( 0.055f, 0.05f, 0.045f, 1 ) );
					burnt.Set( "g_flGtaRoughness", 1f );
					materials.SetOverride( i, burnt );
				}
			}
		}

		var at = WorldPosition + Vector3.Up * 20;
		smoke = Effect( smoke, Health < SmokeBelow && !Wrecked || Wrecked && sinceWrecked < 20, "particles/smoke.prefab", at, Health < FireBelow ? 0.9f : 0.5f );
		fire = Effect( fire, Health < FireBelow && !Wrecked || Wrecked && sinceWrecked < 12, "particles/fire.prefab", at, 0.6f );
	}

	GameObject Effect( GameObject current, bool on, string prefab, Vector3 at, float scale )
	{
		if ( !on )
		{
			if ( current.IsValid() ) current.Destroy();
			return null;
		}
		if ( !current.IsValid() )
		{
			current = GameObject.Clone( prefab, new Transform( at ) );
			if ( !current.IsValid() ) return null;
			current.NetworkMode = NetworkMode.Never;
			current.SetParent( GameObject, true );
			current.LocalScale = scale;
		}
		current.WorldPosition = at;
		return current;
	}
}

/// <summary>
/// A rotor or propeller turning with the engine. Like the game, the real blades show while it's slow and the
/// blurred disc takes over once it's going fast.
/// </summary>
public sealed class GtaSpinner : Component
{
	[Property] public Vector3 Axis { get; set; } = Vector3.Up;
	[Property] public bool Blur { get; set; }
	/// <summary>A wheel: turns with the ground going by, at this radius (inches), instead of with the engine.</summary>
	[Property] public float RollRadius { get; set; }
	Rigidbody rolling;

	GtaCraft craft;
	ModelRenderer renderer;
	bool hasBlur;
	float angle;

	protected override void OnStart()
	{
		craft = GameObject.Root.GetComponent<GtaCraft>();
		renderer = GetComponent<ModelRenderer>();
		var partner = Blur ? null : GameObject.Name.Replace( "static", "moving" );
		hasBlur = partner is not null && GameObject.Parent.Children.Any( c => c.Name == partner );
	}

	protected override void OnUpdate()
	{
		if ( RollRadius > 0 )
		{
			rolling ??= GameObject.Root.GetComponent<Rigidbody>();
			if ( !rolling.IsValid() ) return;
			// Forward along the road turns the top of the wheel forward: backwards about the right axis.
			var along = Vector3.Dot( rolling.Velocity, GameObject.Root.WorldRotation.Forward );
			angle = (angle - (along / RollRadius).RadianToDegree() * Time.Delta) % 360;
			LocalRotation = Rotation.FromAxis( Axis, angle );
			return;
		}

		var engine = craft.IsValid() && craft.Enabled ? craft.Engine : 0;
		var fast = engine > 0.45f;
		if ( renderer.IsValid() ) renderer.Enabled = Blur ? fast : !(fast && hasBlur);

		// Turns per second: the blades wind up to a blur; the blur itself turns slowly so its texture shimmers.
		// A wreck's blades stand still.
		var speed = Blur ? 2.5f : engine * 6;
		if ( craft.IsValid() && !craft.Enabled ) return;
		angle = (angle + speed * 360 * Time.Delta) % 360;
		LocalRotation = Rotation.FromAxis( Axis, angle );
	}
}
