namespace GtaSa;

/// <summary>
/// Grenades, tear gas, molotovs, satchel charges and rockets: thrown or fired from a <see cref="GtaWeapon"/>, then
/// they go off. Grenades on a fuse, rockets and molotovs on impact, satchels when their thrower sets them off.
/// The thrower's machine runs them; what they make is networked.
/// </summary>
public sealed class GtaProjectile : Component, Component.ICollisionListener
{
	public enum Kinds { Grenade, Teargas, Molotov, Satchel, Rocket, Heatseeker }

	[Property, Sync] public Kinds Kind { get; set; }

	/// <summary>Who threw or fired it: blamed for the damage, and not hit by it as it leaves.</summary>
	[Property, Sync] public GameObject Attacker { get; set; }

	/// <summary>What a heat-seeking rocket is after.</summary>
	public GameObject Homing { get; set; }

	const float RocketSpeed = 1600;

	TimeSince sinceLaunched;
	bool spent;
	Rigidbody body;

	/// <summary>Throw or fire one from <paramref name="from"/>.</summary>
	public static GtaProjectile Launch( Kinds kind, Model model, Vector3 from, Vector3 velocity, GameObject attacker )
	{
		var go = new GameObject( false, $"gta {kind.ToString().ToLowerInvariant()}" ) { NetworkMode = NetworkMode.Object };
		go.Tags.Add( "debris" );
		// GTA's models lie along -Y: turn them to face where they're going.
		go.WorldTransform = new Transform( from, Rotation.LookAt( velocity.Normal ) * Rotation.FromYaw( 90 ) );

		var radius = 3f;
		if ( model is not null )
		{
			go.AddComponent<ModelRenderer>().Model = model;
			radius = MathF.Max( 2, MathF.Min( model.Bounds.Size.Length * 0.3f, 8 ) );
		}
		go.AddComponent<SphereCollider>().Radius = radius;

		var body = go.AddComponent<Rigidbody>();
		body.CollisionEventsEnabled = true;
		var rocket = kind is Kinds.Rocket or Kinds.Heatseeker;
		body.Gravity = !rocket;
		body.LinearDamping = rocket ? 0 : 0.1f;

		var projectile = go.AddComponent<GtaProjectile>();
		projectile.Kind = kind;
		projectile.Attacker = attacker;
		go.Enabled = true;
		body.Velocity = velocity;
		if ( !rocket ) body.AngularVelocity = Vector3.Random * 10;
		if ( Networking.IsActive ) go.NetworkSpawn();
		return projectile;
	}

	protected override void OnStart()
	{
		body = GetComponent<Rigidbody>();
		sinceLaunched = 0;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || spent ) return;

		switch ( Kind )
		{
			case Kinds.Grenade when sinceLaunched > 3:
				Explode( 150, 300 );
				break;

			case Kinds.Teargas when sinceLaunched > 1.5f:
				spent = true;
				GtaGas.Release( WorldPosition, Attacker );
				GameObject.Destroy();
				break;

			case Kinds.Molotov when sinceLaunched > 8:
				Burn();
				break;

			case Kinds.Rocket or Kinds.Heatseeker:
				Fly();
				break;
		}
	}

	void Fly()
	{
		if ( sinceLaunched > 8 ) { Explode( 200, 350 ); return; }
		if ( !body.IsValid() ) return;

		var direction = body.Velocity.Normal;
		// A heat seeker turns after its target; a plain rocket flies straight.
		if ( Kind == Kinds.Heatseeker && Homing.IsValid() && sinceLaunched > 0.2f )
		{
			var to = (Homing.WorldPosition + Vector3.Up * 40 - WorldPosition).Normal;
			direction = Vector3.Lerp( direction, to, Time.Delta * 3 ).Normal;
		}

		body.Velocity = direction * RocketSpeed;
		WorldRotation = Rotation.LookAt( direction ) * Rotation.FromYaw( 90 );
	}

	void ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( IsProxy || spent ) return;
		var other = collision.Other.GameObject;
		// Leaving the thrower's hand (or the launcher), it doesn't hit them.
		if ( other.IsValid() && Attacker.IsValid() && other.Root == Attacker.Root && sinceLaunched < 0.5f ) return;

		switch ( Kind )
		{
			case Kinds.Rocket or Kinds.Heatseeker:
				Explode( 200, 350 );
				break;

			case Kinds.Molotov:
				Burn();
				break;

			case Kinds.Satchel:
				// Sticks to what it lands on, and rides along if that moves.
				if ( body.IsValid() ) body.MotionEnabled = false;
				if ( other.IsValid() && other.GetComponentInParent<Rigidbody>() is { } carrier && carrier.GameObject != GameObject )
					GameObject.SetParent( carrier.GameObject, true );
				break;
		}
	}

	/// <summary>Set off every satchel charge <paramref name="attacker"/> has out.</summary>
	public static void Detonate( Scene scene, GameObject attacker )
	{
		foreach ( var charge in scene.GetAllComponents<GtaProjectile>().Where( p => p.Kind == Kinds.Satchel && p.Attacker == attacker ).ToList() )
			charge.Blow();
	}

	[Rpc.Owner]
	void Blow() => Explode( 200, 400 );

	void Explode( float damage, float radius )
	{
		if ( spent ) return;
		spent = true;
		GtaBlast.Spawn( WorldPosition, damage, radius, Attacker, GameObject );
		GameObject.Destroy();
	}

	void Burn()
	{
		if ( spent ) return;
		spent = true;
		// A shatter, and the petrol goes up in a pool of fire where it landed.
		var ground = Scene.Trace.Ray( WorldPosition + Vector3.Up * 20, WorldPosition + Vector3.Down * 200 ).IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "player", "npc", "debris" ).Run();
		GtaFire.Start( ground.Hit ? ground.HitPosition : WorldPosition, Attacker, 110, 9 );
		GameObject.Destroy();
	}
}

/// <summary>The engine's explosion (effects, sound and radius damage), credited to whoever set it off.</summary>
public static class GtaBlast
{
	public const string Prefab = "/prefabs/engine/explosion_med.prefab";

	public static GameObject Spawn( Vector3 at, float damage, float radius, GameObject attacker, GameObject source = null )
	{
		if ( ResourceLibrary.Get<PrefabFile>( Prefab ) is not { } prefab ) return null;
		var go = GameObject.Clone( prefab, new CloneConfig { Transform = new Transform( at ), StartEnabled = false } );
		if ( !go.IsValid() ) return null;

		foreach ( var r in go.GetComponentsInChildren<RadiusDamage>( true ) )
		{
			r.Radius = radius;
			r.DamageAmount = damage;
			r.Attacker = attacker.IsValid() ? attacker : go;
			r.Ignore = source;
			r.DamageTags ??= new();
			r.DamageTags.Add( "explosion" );
		}

		go.Enabled = true;
		if ( Networking.IsActive ) go.NetworkSpawn();
		return go;
	}

	/// <summary>Just the explosion's smoke, on this machine only: no flash, sound or damage.</summary>
	public static void Smoke( Scene scene, Vector3 at, float scale = 1 ) => Part( at, "smoke_particles", scale );

	/// <summary>Just the explosion's fireball, small, on this machine only.</summary>
	public static void Flame( Scene scene, Vector3 at ) => Part( at, "fire_particles", 0.35f );

	static void Part( Vector3 at, string keep, float scale )
	{
		if ( ResourceLibrary.Get<PrefabFile>( Prefab ) is not { } prefab ) return;
		var go = GameObject.Clone( prefab, new CloneConfig { Transform = new Transform( at, Rotation.Identity, scale ), StartEnabled = false } );
		if ( !go.IsValid() ) return;
		go.Flags |= GameObjectFlags.NotNetworked;
		go.NetworkMode = NetworkMode.Never;
		foreach ( var r in go.GetComponentsInChildren<RadiusDamage>( true ).ToList() ) r.Destroy();
		foreach ( var child in go.Children.Where( c => c.Name != keep ).ToList() ) child.Destroy();
		go.Enabled = true;
	}
}

/// <summary>
/// A patch of fire on the ground (a molotov's petrol, a flamethrower's): it sets alight whoever and whatever is in it,
/// and burns out after a while.
/// </summary>
public sealed class GtaFire : Component
{
	public const string IgnitePrefab = "/prefabs/engine/ignite.prefab";

	[Property] public float Radius { get; set; } = 100;
	[Property] public float Lifetime { get; set; } = 8;
	[Property] public GameObject Attacker { get; set; }

	TimeSince sinceLit;
	TimeUntil nextCheck;

	protected override void OnStart() => sinceLit = 0;

	public static GtaFire Start( Vector3 at, GameObject attacker, float radius, float lifetime )
	{
		var go = new GameObject( false, "gta fire" ) { NetworkMode = NetworkMode.Object, WorldPosition = at };
		go.Tags.Add( "debris" );

		// The engine's flames come off a model's surface: a flat, unseen disc the size of the patch.
		var disc = go.AddComponent<ModelRenderer>();
		disc.Model = Model.Load( "models/dev/sphere.vmdl" );
		disc.RenderOptions.Game = false;
		disc.RenderType = ModelRenderer.ShadowRenderType.Off;
		go.WorldScale = new Vector3( radius / 32, radius / 32, 0.05f );

		var fire = go.AddComponent<GtaFire>();
		fire.Radius = radius;
		fire.Lifetime = lifetime;
		fire.Attacker = attacker;
		go.Enabled = true;

		if ( ResourceLibrary.Get<PrefabFile>( IgnitePrefab ) is { } prefab )
		{
			var flames = GameObject.Clone( prefab, new CloneConfig { Parent = go, Transform = global::Transform.Zero, StartEnabled = true } );
			// The patch itself isn't hurt; what's standing in it is (see OnFixedUpdate).
			foreach ( var d in flames.GetComponentsInChildren<FireDamage>( true ) ) d.Destroy();
			flames.RunEvent<ParticleModelEmitter>( x => x.Target = go );
		}

		if ( Networking.IsActive ) go.NetworkSpawn();
		return fire;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;
		if ( sinceLit > Lifetime ) { GameObject.Destroy(); return; }
		if ( !nextCheck ) return;
		nextCheck = 0.3f;

		foreach ( var root in Scene.FindInPhysics( new Sphere( WorldPosition + Vector3.Up * 30, Radius ) ).Select( o => o.Root ).Distinct().ToList() )
			if ( root != GameObject && !root.Tags.Has( "debris" ) ) Ignite( root, Attacker );
	}

	/// <summary>
	/// Set something alight: it burns for a few seconds (people) or until it's put out or broken (anything else).
	/// Fire is tagged "fire" and "burn", so cars catch and people cry out.
	/// </summary>
	public static void Ignite( GameObject target, GameObject attacker, float seconds = 5 )
	{
		if ( !target.IsValid() || Burning( target ) || ResourceLibrary.Get<PrefabFile>( IgnitePrefab ) is not { } prefab ) return;
		if ( !target.Components.GetAll<Component.IDamageable>().Any() ) return;

		var fire = GameObject.Clone( prefab, new CloneConfig { Parent = target, Transform = global::Transform.Zero, StartEnabled = true } );
		if ( !fire.IsValid() ) return;
		fire.RunEvent<ParticleModelEmitter>( x => x.Target = target );
		if ( fire.Network.Active ) fire.Network.Refresh( fire );
		if ( target.GetComponent<GtaPed>() is not null || target.GetComponent<PlayerController>() is not null ) _ = PutOutLater( fire, seconds );
	}

	public static bool Burning( GameObject target ) => target.GetComponentInChildren<FireDamage>( true ).IsValid();

	/// <summary>Put out fires within <paramref name="radius"/>: patches on the ground and anything burning.</summary>
	public static void Extinguish( Scene scene, Vector3 at, float radius )
	{
		foreach ( var patch in scene.GetAllComponents<GtaFire>().Where( f => f.WorldPosition.Distance( at ) < radius + f.Radius ).ToList() )
			patch.GameObject.Destroy();
		foreach ( var root in scene.FindInPhysics( new Sphere( at, radius ) ).Select( o => o.Root ).Distinct().ToList() )
			foreach ( var fire in root.GetComponentsInChildren<FireDamage>( true ).ToList() )
				fire.GameObject.Destroy();
	}

	static async Task PutOutLater( GameObject fire, float seconds )
	{
		await GameTask.DelaySeconds( seconds );
		if ( fire.IsValid() ) fire.Destroy();
	}
}

/// <summary>Tear gas: a cloud that chokes whoever stands in it, a little at a time.</summary>
public sealed class GtaGas : Component
{
	[Property] public GameObject Attacker { get; set; }
	const float Radius = 200, Lifetime = 10;

	TimeSince sinceReleased;
	TimeUntil nextChoke;

	protected override void OnStart() => sinceReleased = 0;

	public static void Release( Vector3 at, GameObject attacker )
	{
		var go = new GameObject( false, "gta tear gas" ) { NetworkMode = NetworkMode.Object, WorldPosition = at };
		go.AddComponent<GtaGas>().Attacker = attacker;
		go.Enabled = true;
		if ( Networking.IsActive ) go.NetworkSpawn();
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;
		if ( sinceReleased > Lifetime ) { GameObject.Destroy(); return; }
		if ( !nextChoke ) return;
		nextChoke = 0.5f;

		foreach ( var root in Scene.FindInPhysics( new Sphere( WorldPosition + Vector3.Up * 40, Radius ) ).Select( o => o.Root ).Distinct().ToList() )
		{
			if ( root.GetComponent<GtaPed>() is null && root.GetComponent<PlayerController>() is null ) continue;
			var info = new DamageInfo( 2, Attacker.IsValid() ? Attacker : GameObject, GameObject ) { Position = root.WorldPosition, Tags = { "gas" } };
			foreach ( var victim in root.Components.GetAll<Component.IDamageable>().ToList() ) victim.OnDamage( info );
		}
	}

	TimeUntil nextPuff;

	protected override void OnUpdate()
	{
		// A haze where it hangs: the smoke of the engine's explosion, without the bang, a puff at a time.
		if ( !nextPuff || sinceReleased > Lifetime - 2 ) return;
		nextPuff = 0.8f;
		var at = WorldPosition + new Vector3( Random.Shared.Float( -1, 1 ), Random.Shared.Float( -1, 1 ), 0.2f ) * Radius * 0.5f;
		GtaBlast.Smoke( Scene, at );
	}
}
