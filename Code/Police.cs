using Sandbox.Npcs;

namespace GtaSa;

/// <summary>
/// The wanted level, like the game's: crimes the police see (or that are bad enough to be heard about) bring stars,
/// stars bring police (cars that race to you and officers who get out, chase, arrest and, from two stars, shoot),
/// and staying out of their sight long enough loses them. Busted costs $100 and your guns at the nearest station;
/// wasted clears it. Police bribes take a star off.
/// </summary>
public sealed class GtaWanted : Component
{
	static readonly float[] Thresholds = [0, 1, 10, 25, 50, 90, 150]; // heat for each star

	static GtaWanted instance;
	static float heat;
	static TimeSince sinceSeen;
	static float unseen;
	static TimeSince sinceWanted;

	readonly List<GameObject> cops = new();
	readonly List<GameObject> cars = new();
	TimeUntil nextCheck, nextSpawn;
	TimeSince bustedFor;
	bool spawning;

	public static int Level
	{
		get => GtaHud.WantedLevel;
		private set => GtaHud.WantedLevel = Math.Clamp( value, 0, 6 );
	}

	protected override void OnStart() => instance = this;

	protected override void OnDestroy()
	{
		if ( instance == this ) instance = null;
		Level = 0;
		heat = 0;
		foreach ( var go in cops.Concat( cars ) ) if ( go.IsValid() ) go.Destroy();
	}

	/// <summary>
	/// Someone did something the police care about. Only players are wanted. A small crime needs a witness in
	/// uniform; <paramref name="extra"/> is heat that counts whoever saw it (a killing gets you noticed).
	/// </summary>
	public static void Crime( GameObject instigator, float severity, float extra = 0 )
	{
		if ( instance is null || PlayerOf( instigator ) is not { } player ) return;
		var witnessed = instance.CopSees( player.WorldPosition, 50 * GtaConvert.Scale );
		var added = (witnessed ? severity * 2 : 0) + extra;
		if ( added <= 0 ) return;

		heat += added;
		var level = 0;
		while ( level < 6 && heat >= Thresholds[level + 1] ) level++;
		if ( Level == 0 && level > 0 ) sinceWanted = 0;
		if ( level > Level ) Level = level;
		sinceSeen = 0;
	}

	/// <summary>A police bribe: one star less.</summary>
	public static void Bribe()
	{
		if ( Level == 0 ) return;
		Level--;
		heat = Thresholds[Level];
	}

	/// <summary>Not wanted any more (lost them, busted or wasted).</summary>
	public static void Clear()
	{
		unseen = 0;
		Level = 0;
		heat = 0;
		GtaHud.WantedFlashing = false;
		if ( instance is null ) return;
		foreach ( var cop in instance.cops ) if ( cop.IsValid() && cop.GetComponent<GtaPed>() is { } ped ) ped.Pursue = null;
		foreach ( var car in instance.cars ) if ( car.GetComponent<GtaDriver>() is { } driver ) driver.Chase = null;
	}

	static PlayerController PlayerOf( GameObject go )
	{
		for ( var o = go; o.IsValid(); o = o.Parent )
			if ( o.GetComponent<PlayerController>() is { } controller ) return controller;
		return null;
	}

	bool CopSees( Vector3 at, float range )
	{
		foreach ( var cop in cops )
		{
			if ( !cop.IsValid() || cop.WorldPosition.Distance( at ) > range ) continue;
			var eye = cop.WorldPosition + Vector3.Up * 60;
			var tr = Scene.Trace.Ray( eye, at + Vector3.Up * 40 ).WithoutTags( "player", "npc", "ragdoll", "debris", "trigger" ).Run();
			if ( !tr.Hit ) return true;
		}
		return false;
	}

	protected override void OnUpdate()
	{
		if ( IsProxy ) return;
		GtaHud.WantedFlashing = Level > 0 && sinceSeen > 3;
		if ( !nextCheck ) return;
		nextCheck = 0.25f;

		cops.RemoveAll( c => !c.IsValid() || c.GetComponent<GtaPed>() is not { } ped || ped.Health <= 0 );
		cars.RemoveAll( c => !c.IsValid() );

		var player = Scene.GetAllComponents<PlayerController>().FirstOrDefault( p => !p.IsProxy ) ?? Scene.GetAllComponents<PlayerController>().FirstOrDefault();
		Cull( player );
		if ( Level == 0 || !player.IsValid() ) return;

		// Seen by an officer (or one is right on you): the search starts over. The stars only go once you're
		// out of sight and well away from every officer about.
		var nearest = cops.Count == 0 ? float.MaxValue : cops.Min( c => c.WorldPosition.Distance( player.WorldPosition ) );
		if ( nearest < 25 * GtaConvert.Scale || CopSees( player.WorldPosition, 60 * GtaConvert.Scale ) ) { sinceSeen = 0; unseen = 0; }
		else if ( nearest > 60 * GtaConvert.Scale && sinceWanted > 20 ) unseen += 0.25f;
		if ( unseen > 15 + 8 * Level ) { Clear(); return; }

		foreach ( var cop in cops )
			if ( cop.GetComponent<GtaPed>() is { IsSeated: false } ped ) ped.Pursue = player.GameObject;

		CheckBusted( player );

		// More stars, more police.
		if ( nextSpawn && !spawning )
		{
			nextSpawn = 2.5f;
			var onFoot = cops.Count( c => c.GetComponent<GtaPed>() is { IsSeated: false } );
			if ( cars.Count < Math.Min( Level, 3 ) ) SpawnCar( player );
			else if ( onFoot < Math.Min( 1 + Level * 2, 10 ) ) SpawnCop( player );
		}
	}

	/// <summary>Police left behind once you've lost them (or got far away) go when nobody's looking.</summary>
	void Cull( PlayerController player )
	{
		var camera = Scene.Camera;
		foreach ( var go in cops.Concat( cars ).ToList() )
		{
			if ( go.GetComponent<GtaDriver>() is { TakenByPlayer: true } ) { cars.Remove( go ); continue; }
			var distance = player.IsValid() ? go.WorldPosition.Distance( player.WorldPosition ) : float.MaxValue;
			var inView = camera.IsValid() && Vector3.Dot( (go.WorldPosition - camera.WorldPosition).Normal, camera.WorldRotation.Forward ) > 0.5f;
			if ( distance > 300 * GtaConvert.Scale || (Level == 0 && distance > 50 * GtaConvert.Scale && !inView) )
			{
				cops.Remove( go );
				cars.Remove( go );
				go.Destroy();
			}
		}
	}

	/// <summary>An officer's hands on you while you're stood still (or hardly moving): busted.</summary>
	void CheckBusted( PlayerController player )
	{
		var close = cops.Any( c => c.GetComponent<GtaPed>() is { IsSeated: false } && c.WorldPosition.Distance( player.WorldPosition ) < 1.8f * GtaConvert.Scale );
		// Anything short of running: a walk won't shake them off.
		var slow = player.Velocity.WithZ( 0 ).Length < 3f * GtaConvert.Scale;
		var seated = Scene.GetAllComponents<BaseChair>().Any( c => c.GetOccupant() == player );
		if ( !close || !slow || seated ) { bustedFor = 0; return; }
		if ( bustedFor < 1.5f ) return;

		bustedFor = 0;
		Busted( player );
	}

	void Busted( PlayerController player )
	{
		var station = Station( GtaPopulation.ToGta( player.WorldPosition ) );
		Clear();
		GtaHud.Money = Math.Max( 0, GtaHud.Money - 100 );
		TakeGuns( player.GameObject );
		foreach ( var cop in cops ) cop.Destroy();
		cops.Clear();
		Arrested( player.GameObject, GtaPopulation.ToWorld( station ) );
	}

	[Rpc.Broadcast]
	void Arrested( GameObject player, Vector3 station )
	{
		if ( player?.GetComponent<PlayerController>() is not { IsProxy: false } controller ) return;
		GtaHud.ShowMessage( "busted" );
		controller.WorldPosition = station;
		controller.Body?.Velocity = Vector3.Zero;
	}

	/// <summary>Busted: the police keep your guns, like the game.</summary>
	static void TakeGuns( GameObject player )
	{
		var inventory = player.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "PlayerInventory" );
		var remove = inventory is null ? null : Game.TypeLibrary.GetType( inventory.GetType() )?.Methods
			.FirstOrDefault( m => m.Name == "Remove" && m.Parameters.Length == 1 );
		foreach ( var gun in player.GetComponentsInChildren<GtaWeapon>( true ).Where( g => g.UsesAmmo ).ToList() )
		{
			if ( remove is not null ) remove.Invoke( inventory, [gun] );
			else gun.GameObject.Destroy();
		}
	}

	// ----- where, and who --------------------------------------------------------------------------------

	enum Area { LosSantos, SanFierro, LasVenturas, Country }

	static Area AreaOf( Vector3 gta ) =>
		gta.x > 600 && gta.y > 550 ? Area.LasVenturas
		: gta.x < -1150 && gta.y > -1100 ? Area.SanFierro
		: gta.x > 50 && gta.y < -800 ? Area.LosSantos
		: Area.Country;

	static Vector3 Station( Vector3 gta ) => AreaOf( gta ) switch
	{
		Area.LosSantos => new Vector3( 1543, -1675, 14 ),
		Area.SanFierro => new Vector3( -1605, 718, 7 ),
		Area.LasVenturas => new Vector3( 2290, 2425, 11 ),
		_ => new Vector3( 627, -571, 17 ),
	};

	static (string Car, string[] Officers) Force( Vector3 gta ) => AreaOf( gta ) switch
	{
		Area.LosSantos => ("copcarla", ["lapd1"]),
		Area.SanFierro => ("copcarsf", ["sfpd1"]),
		Area.LasVenturas => ("copcarvg", ["lvpd1"]),
		_ => ("copcarru", ["csher", "dsher"]),
	};

	static string Prefab( string kind, string model ) => GtaSaMount.ResourcePath( $"entities/{kind}/gtasa_{model}", ".prefab" );

	async void SpawnCop( PlayerController player )
	{
		if ( GtaPopulation.Instance is not { } population || population.FootSpawn( player.WorldPosition ) is not { } at ) return;
		spawning = true;
		try
		{
			var (_, officers) = Force( GtaPopulation.ToGta( at ) );
			var cop = await population.Spawn( Prefab( "npcs", Random.Shared.FromArray( officers ) ), new Transform( at ) );
			if ( !cop.IsValid() ) return;
			if ( !this.IsValid() ) { cop.Destroy(); return; }
			cop.AddComponent<GtaCop>();
			if ( Networking.IsActive ) cop.NetworkSpawn();
			cops.Add( cop );
		}
		finally { spawning = false; }
	}

	async void SpawnCar( PlayerController player )
	{
		if ( GtaPopulation.Instance is not { } population || population.RoadSpawn( player.WorldPosition ) is not { } road ) return;
		spawning = true;
		try
		{
			var (carModel, officers) = Force( GtaPopulation.ToGta( road.Position ) );
			var car = await population.Spawn( Prefab( "vehicles", carModel ), new Transform( road.Position + Vector3.Up * 30, Rotation.LookAt( road.Forward.WithZ( 0 ) ) ) );
			if ( !car.IsValid() ) return;
			if ( !this.IsValid() ) { car.Destroy(); return; }

			var driver = car.AddComponent<GtaDriver>();
			driver.Begin( road.Node, road.Link );
			driver.Chase = player.GameObject;
			if ( Networking.IsActive ) car.NetworkSpawn();
			cars.Add( car );

			var cop = await population.Spawn( Prefab( "npcs", Random.Shared.FromArray( officers ) ), new Transform( road.Position + Vector3.Up * 600 ) );
			if ( !cop.IsValid() ) return;
			if ( !car.IsValid() ) { cop.Destroy(); return; }
			foreach ( var c in cop.GetComponentsInChildren<Collider>() ) c.Enabled = false;
			cop.AddComponent<GtaCop>();
			var npc = cop.GetComponent<GtaPed>();
			var chair = car.GetComponentInChildren<BaseChair>();
			if ( Networking.IsActive ) cop.NetworkSpawn();
			if ( npc.IsValid() && chair.IsValid() && driver.HasPedals && npc.EnterSeat( chair ) )
			{
				driver.Driver = npc;
				cops.Add( cop );
				car.GetComponent<GtaVehicleAudio>()?.SirenOn( true );
				return;
			}

			// No way to drive it: the officer starts on foot next to it.
			GtaPed.Solid( cop );
			cop.WorldPosition = road.Position + road.Forward.Cross( Vector3.Up ) * 150;
			cops.Add( cop );
		}
		finally { spawning = false; }
	}
}

/// <summary>
/// A police officer: at one star runs you down with a nightstick to cuff you, from two stars draws a pistol
/// and shoots at whoever is wanted.
/// </summary>
public sealed class GtaCop : Component
{
	const float Range = 30; // metres
	const float Reach = 1.7f; // metres, for the nightstick

	GtaPed ped;
	GameObject gun;
	string held;
	TimeUntil nextShot = 1;
	TimeUntil nextSwing;

	protected override void OnStart()
	{
		ped = GetComponent<GtaPed>();
		ped?.Health = 60;
		// Officers run after you; they don't stroll.
		GetComponent<Sandbox.Npcs.Layers.NavigationLayer>()?.RunDistance = 0;
	}

	/// <summary>The nightstick at one star, the pistol from two.</summary>
	void Hold( string weapon )
	{
		if ( held == weapon ) return;
		held = weapon;
		gun?.Destroy();
		gun = InHand( this, weapon );
	}

	/// <summary>A weapon model (by the game's name) in a ped's right hand, or null.</summary>
	internal static GameObject InHand( Component ped, string weapon )
	{
		var renderer = ped.GetComponentInChildren<SkinnedModelRenderer>();
		var mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		if ( weapon is null || renderer?.Model is null || mount?.ModelPath( weapon ) is not { } path || Model.Load( path ) is not { IsError: false } model ) return null;

		var hand = renderer.Model.Bones.AllBones.FirstOrDefault( b => b.Name.Contains( "R Hand", StringComparison.OrdinalIgnoreCase ) || b.Name.Contains( "r_hand", StringComparison.OrdinalIgnoreCase ) );
		if ( hand is null ) return null;
		renderer.CreateBoneObjects = true; // only armed peds pay for bone objects
		if ( renderer.GetBoneObject( hand.Name ) is not { } bone ) return null;

		var gun = new GameObject( bone, true, "held " + weapon ) { LocalPosition = new Vector3( 4, 0, 0 ), LocalRotation = Rotation.FromYaw( 90 ) };
		gun.AddComponent<ModelRenderer>().Model = model;
		if ( weapon != "nitestick" ) gun.AddComponent<GtaHeldGun>().Ped = ped.GameObject;
		return gun;
	}

	protected override void OnUpdate()
	{
		if ( !ped.IsValid() || ped.Health <= 0 ) return;
		Hold( GtaWanted.Level < 2 ? "nitestick" : "colt45" );
		if ( IsProxy || ped.IsSeated || ped.Pursue is not { } target || !target.IsValid() ) return;

		if ( GtaWanted.Level < 2 ) { Club( target ); return; }
		if ( !nextShot ) return;

		var from = WorldPosition + Vector3.Up * 55;
		var aim = target.WorldPosition + Vector3.Up * 45;
		if ( from.Distance( aim ) > Range * GtaConvert.Scale ) return;

		var los = Scene.Trace.Ray( from, aim ).IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "player", "npc", "ragdoll", "debris", "trigger" ).Run();
		nextShot = Random.Shared.Float( 0.6f, 1.3f );
		if ( los.Hit ) return;

		WorldRotation = Rotation.FromYaw( Rotation.LookAt( (aim - from).WithZ( 0 ) ).Yaw() );
		Fire( from, aim );

		// Not every shot finds you, and fewer the further away (or faster) you are.
		var chance = 0.4f - from.Distance( aim ) / (Range * GtaConvert.Scale) * 0.3f;
		if ( Random.Shared.Float() > chance ) return;

		var damage = 3 + GtaWanted.Level;
		var info = new DamageInfo( damage, GameObject, gun ) { Position = aim, Tags = { "bullet" } };
		foreach ( var victim in target.Components.GetAll<Component.IDamageable>().ToList() ) victim.OnDamage( info );
	}

	/// <summary>Within reach, a swing of the nightstick: it hurts a little and stops you in your tracks, so the cuffs go on.</summary>
	void Club( GameObject target )
	{
		var to = target.WorldPosition - WorldPosition;
		if ( !nextSwing || to.WithZ( 0 ).Length > Reach * GtaConvert.Scale || MathF.Abs( to.z ) > 60 ) return;
		nextSwing = Random.Shared.Float( 1.1f, 1.6f );

		WorldRotation = Rotation.FromYaw( Rotation.LookAt( to.WithZ( 0 ) ).Yaw() );
		Swing( target.WorldPosition + Vector3.Up * 50 );
		var info = new DamageInfo( 4, GameObject, gun ) { Position = target.WorldPosition + Vector3.Up * 50, Tags = { "melee" } };
		foreach ( var victim in target.Components.GetAll<Component.IDamageable>().ToList() ) victim.OnDamage( info );
		Stagger( target );
	}

	[Rpc.Broadcast]
	void Swing( Vector3 at )
	{
		var sound = Sound.Play( "weapons/crowbar/sounds/crowbar.hit.sound", at );
		if ( sound.IsValid() ) sound.Volume = 0.8f;
	}

	/// <summary>Knocked off your stride, on whoever's machine drives that player.</summary>
	[Rpc.Broadcast]
	static void Stagger( GameObject target )
	{
		if ( target?.GetComponent<PlayerController>() is not { IsProxy: false } controller || controller.Body is not { } body ) return;
		body.Velocity = body.Velocity.WithX( 0 ).WithY( 0 );
	}

	[Rpc.Broadcast]
	void Fire( Vector3 from, Vector3 to )
	{
		var file = SoundFile.Load( VehicleSoundBanks.Path( GtaWeaponSounds.Bank, Random.Shared.Int( 0, 1 ) ) );
		if ( file is null ) return;
		var sound = Sound.PlayFile( file );
		if ( sound.IsValid() ) sound.Position = from;
	}
}

/// <summary>
/// Keeps a ped's gun pointing the way the ped faces, barrel out of the fist. The peds have no aiming
/// animations, so following the hand's own rotation buries the gun in the hip.
/// </summary>
public sealed class GtaHeldGun : Component
{
	public GameObject Ped { get; set; }

	protected override void OnPreRender()
	{
		if ( !Ped.IsValid() ) return;
		// The game's weapon models lie along -Y.
		WorldRotation = Rotation.LookAt( Ped.WorldRotation.Forward ) * Rotation.FromYaw( 90 );
	}
}
