namespace GtaSa;

/// <summary>
/// The game's pickups around the map: weapons, health, body armour and police bribes, where the game's own
/// mission script puts them (see <see cref="ScmPickups"/>), plus the cash people drop when they die. They spin
/// and bob like the game's, appear as you get near, and come back a while after you take them.
/// </summary>
public sealed class GtaPickups : Component
{
	const float Near = 120, Far = 160; // metres
	const float Respawn = 60; // seconds

	sealed class Spot
	{
		public string Kind, Model, Weapon;
		public int Amount;
		public Vector3 World;
		public GameObject Spawned;
		public TimeUntil Back;
		public bool Once;
	}

	readonly List<Spot> spots = new();
	TimeUntil nextCheck;
	static GtaPickups instance;

	protected override void OnStart()
	{
		instance = this;
		if ( Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) is not GtaSaMount mount ) return;

		var weapons = GtaWeaponStats.All.ToDictionary( w => w.Model, StringComparer.OrdinalIgnoreCase );
		foreach ( var p in mount.Pickups )
		{
			var name = p.ModelName ?? mount.ModelName( p.ModelId );
			if ( name is null ) continue;

			var spot = new Spot { World = GtaPopulation.ToWorld( p.Position ), Model = mount.ModelPath( name ) };
			if ( weapons.TryGetValue( name, out var weapon ) )
			{
				spot.Kind = "weapon";
				spot.Weapon = GtaSaMount.ResourcePath( $"entities/weapons/gtasa_{weapon.Model}", ".prefab" );
				spot.Amount = p.Ammo;
			}
			else if ( name is "health" or "bodyarmour" or "bribe" ) spot.Kind = name;
			else continue; // info markers, keycards and other mission props

			if ( spot.Model is null ) continue;
			spots.Add( spot );
		}
		Log.Info( $"[gtasa] {spots.Count} pickups" );
	}

	protected override void OnDestroy()
	{
		if ( instance == this ) instance = null;
		foreach ( var s in spots ) if ( s.Spawned.IsValid() ) s.Spawned.Destroy();
	}

	/// <summary>Cash where someone died, like the game drops it.</summary>
	public static void DropMoney( Vector3 world, int amount )
	{
		if ( instance is not { } p || !Networking.IsHost && Networking.IsActive ) return;
		var mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		var model = mount?.ModelPath( "money" );
		if ( model is null ) return;
		p.spots.Add( new Spot { Kind = "money", Model = model, Amount = amount, World = world + Vector3.Up * 20, Once = true } );
		p.nextCheck = 0;
	}

	protected override void OnUpdate()
	{
		if ( IsProxy || !nextCheck ) return;
		nextCheck = 0.5f;

		var players = Scene.GetAllComponents<PlayerController>().Select( p => p.WorldPosition ).ToList();
		foreach ( var spot in spots.ToList() )
		{
			var distance = players.Count == 0 ? float.MaxValue : players.Min( p => p.Distance( spot.World ) );
			if ( spot.Spawned.IsValid() )
			{
				if ( distance > Far * GtaConvert.Scale ) { spot.Spawned.Destroy(); spot.Spawned = null; }
			}
			else if ( spot.Back && distance < Near * GtaConvert.Scale )
				Spawn( spot );
		}
	}

	void Spawn( Spot spot )
	{
		var model = Model.Load( spot.Model );
		if ( model is null || model.IsError ) return;

		// Cash lies on the ground where it fell; everything else hovers at waist height, like the game's.
		var money = spot.Kind == "money";
		var go = new GameObject( true, $"pickup {spot.Kind}" ) { WorldPosition = Ground( spot.World ) + Vector3.Up * (money ? 0.5f - model.Bounds.Mins.z : 30) };
		go.AddComponent<ModelRenderer>().Model = model;
		var pickup = go.AddComponent<GtaPickup>();
		pickup.Bob = !money;
		pickup.Taken = player => Take( spot, player );
		if ( Networking.IsActive ) go.NetworkSpawn();
		spot.Spawned = go;
	}

	Vector3 Ground( Vector3 at )
	{
		// Not the body of whoever dropped it, nor anything else that moves.
		var tr = Scene.Trace.Ray( at + Vector3.Up * 60, at + Vector3.Down * 300 ).WithoutTags( "player", "npc", "trigger", "debris", "ragdoll", "removable", "playercontroller" ).Run();
		return tr.Hit ? tr.HitPosition : at;
	}

	bool Take( Spot spot, PlayerController controller )
	{
		var player = controller.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "Player" );
		var type = player is null ? null : Game.TypeLibrary.GetType( player.GetType() );

		switch ( spot.Kind )
		{
			case "weapon":
				var inventory = controller.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "PlayerInventory" );
				var pickup = inventory is null ? null : Game.TypeLibrary.GetType( inventory.GetType() )?.Methods
					.FirstOrDefault( m => m.Name == "Pickup" && m.Parameters.Length == 2 && m.Parameters[0].ParameterType == typeof( string ) );
				if ( pickup is null ) return false;
				_ = GiveWeapon( pickup, inventory, spot.Weapon );
				break;

			case "health":
				if ( type?.GetProperty( "Health" ) is not { } health ) return false;
				var max = type.GetProperty( "MaxHealth" )?.GetValue( player ) is float m ? m : 100;
				if ( health.GetValue( player ) is float h && h >= max ) return false; // the game leaves it when you're healthy
				health.SetValue( player, max );
				break;

			case "bodyarmour":
				if ( type?.GetProperty( "Armour" ) is not { } armour ) return false;
				var maxArmour = type.GetProperty( "MaxArmour" )?.GetValue( player ) is float ma ? ma : 100;
				if ( armour.GetValue( player ) is float a && a >= maxArmour ) return false;
				armour.SetValue( player, maxArmour );
				break;

			case "bribe":
				GtaWanted.Bribe();
				break;

			case "money":
				GtaHud.Money += spot.Amount;
				break;
		}

		// The game's pickup chimes: one for weapons, another for cash, health and armour.
		PickupSound( controller.WorldPosition, spot.Kind == "weapon" ? 27 : 16 );

		spot.Spawned = null;
		if ( spot.Once ) spots.Remove( spot );
		else spot.Back = Respawn;
		return true;
	}

	/// <summary>The game's frontend bank (GENRL 52), where its pickup and menu sounds live.</summary>
	const int FrontendBank = 52;

	[Rpc.Broadcast]
	static void PickupSound( Vector3 at, int index )
	{
		if ( SoundFile.Load( VehicleSoundBanks.Path( FrontendBank, index ) ) is not { } file ) return;
		var sound = Sound.PlayFile( file );
		if ( sound.IsValid() ) sound.Position = at;
	}

	/// <summary>Hand a weapon prefab to a player, as walking over its pickup would. False if they have no inventory.</summary>
	public static bool Give( PlayerController controller, string prefab )
	{
		var inventory = controller.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "PlayerInventory" );
		var pickup = inventory is null ? null : Game.TypeLibrary.GetType( inventory.GetType() )?.Methods
			.FirstOrDefault( m => m.Name == "Pickup" && m.Parameters.Length == 2 && m.Parameters[0].ParameterType == typeof( string ) );
		if ( pickup is null ) return false;
		_ = GiveWeapon( pickup, inventory, prefab );
		return true;
	}

	static async Task GiveWeapon( MethodDescription pickup, Component inventory, string prefab )
	{
		// Load it first: the mount builds its prefabs on first use.
		await ResourceLibrary.LoadAsync<PrefabFile>( prefab );
		if ( inventory.IsValid() ) pickup.Invoke( inventory, [prefab, true] );
	}
}

/// <summary>One pickup: spins, bobs, and is taken when a player walks into it.</summary>
public sealed class GtaPickup : Component
{
	public Func<PlayerController, bool> Taken { get; set; }

	/// <summary>Bob up and down as well as spin (dropped cash just lies there and turns).</summary>
	public bool Bob { get; set; } = true;

	Vector3 home;

	protected override void OnStart() => home = WorldPosition;

	protected override void OnUpdate()
	{
		var t = Time.Now;
		WorldRotation = Rotation.FromYaw( t * 120 % 360 );
		if ( Bob ) WorldPosition = home + Vector3.Up * MathF.Sin( t * 3 ) * 4;

		if ( IsProxy || Taken is null ) return;
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( player.WorldPosition.Distance( home.WithZ( player.WorldPosition.z ) ) > 50 || MathF.Abs( player.WorldPosition.z - home.z ) > 100 ) continue;
			if ( Taken( player ) ) { GameObject.Destroy(); return; }
		}
	}
}
