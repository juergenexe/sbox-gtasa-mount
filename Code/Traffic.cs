using GtaSa.Formats;
using Sandbox.Animation;

namespace GtaSa;

/// <summary>
/// Fills the streets around every player the way the game does: people walking the game's footpaths and cars
/// driving its roads, made a little way off and cleared away once nobody is near. Only the host runs it; what it
/// makes is networked like anything else.
/// </summary>
public sealed class GtaPopulation : Component
{
	[ConVar( "gtasa_peds", Saved = true, Help = "The most people walking around near each player on San Andreas maps (0 for none). How many there are follows the game's own numbers for the area and time of day." )]
	public static int PedCount { get; set; } = 80;

	[ConVar( "gtasa_traffic", Saved = true, Help = "The most cars driving around near each player on San Andreas maps (0 for none). How many there are follows the game's own numbers for the area and time of day." )]
	public static int CarCount { get; set; } = 45;

	[ConVar( "gtasa_density", Saved = true, Help = "Scales the game's own population numbers (1 = as in the game; the default is busier)." )]
	public static float Density { get; set; } = 3;

	const float Inner = 70, Outer = 170, Gone = 230; // metres

	internal static Vector3 ToWorld( Vector3 gta ) => new Vector3( gta.y, -gta.x, gta.z ) * GtaConvert.Scale;
	internal static Vector3 ToGta( Vector3 world ) => new Vector3( -world.y, world.x, world.z ) / GtaConvert.Scale;

	readonly List<GameObject> peds = new();
	readonly List<GameObject> cars = new();
	NodeGrid roads, footpaths;
	GtaSaMount mount;
	TimeUntil nextTick;

	internal static GtaPopulation Instance { get; private set; }

	/// <summary>A lane on a road the right distance from a player, out of sight: where police come from.</summary>
	internal (Vector3 Position, Vector3 Forward, PathNetwork.Node Node, PathNetwork.Link Link)? RoadSpawn( Vector3 player )
	{
		if ( roads is null || PickNode( roads, player ) is not { } node ) return null;
		var links = node.Links.Where( l => l.Lanes > 0 ).ToList();
		if ( links.Count == 0 ) return null;
		var link = Random.Shared.FromList( links );
		var (position, forward) = GtaDriver.LanePoint( node, link, 0 );
		return Ground( position ) is { } ground ? (ground, forward, node, link) : null;
	}

	/// <summary>A spot on a footpath the right distance from a player, out of sight.</summary>
	internal Vector3? FootSpawn( Vector3 player ) =>
		footpaths is not null && PickNode( footpaths, player ) is { } node ? Ground( ToWorld( node.Position ) ) : null;

	/// <summary>Clone a mount prefab (loading it first if needed).</summary>
	internal Task<GameObject> Spawn( string path, Transform at ) => Clone( path, at );

	protected override void OnStart()
	{
		Instance = this;
		mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		var paths = mount?.Paths;
		if ( paths is null ) return;

		// Boats have their own nodes on the water; ambulances and fire engines have lanes nobody else uses.
		roads = new NodeGrid( paths.Roads.Where( n => !n.Boats && !n.EmergencyOnly && n.Links.Count > 0 ) );
		footpaths = new NodeGrid( paths.Footpaths.Where( n => n.Links.Count > 0 ) );
	}

	protected override void OnUpdate()
	{
		if ( roads is null || !nextTick ) return;
		if ( Networking.IsActive && !Networking.IsHost ) return;
		nextTick = 0.4f;

		// Nobody about (dead, waiting to respawn): leave everything where it is rather than clearing the streets.
		var players = Scene.GetAllComponents<PlayerController>().Select( p => p.WorldPosition ).ToList();
		if ( players.Count == 0 ) return;
		Cull( peds, players, Scene.Camera );
		Cull( cars, players, Scene.Camera );
		SweepStrays( players );

		// Nobody walks the streets of an interior (and the host's player being inside one stops it filling up).
		if ( GtaInteriors.Current != 0 ) return;

		var anchor = Random.Shared.FromList( players );
		pedPool.Tick( this, WantedPeds( anchor ) );
		carPool.Tick( this, WantedCars( anchor ) );

		// As many as the game has about at this place and hour (popcycle.dat), up to the convars' limits.
		var (pedTarget, carTarget) = Targets( players );
		if ( peds.Count < pedTarget && pedPool.Any ) SpawnPed( anchor );
		else if ( cars.Count < carTarget && carPool.Any && pedPool.Any ) SpawnCar( anchor );

		// Well short (just arrived, or the area got busier): fill up faster, still one at a time to spread the cost.
		if ( peds.Count < pedTarget * 0.7f || cars.Count < carTarget * 0.7f ) nextTick = 0.15f;
	}

	static float Hour => GtaTimeCycle.Current?.Hour ?? 12;

	/// <summary>How many peds and cars the game wants around the players, summed over them.</summary>
	(int Peds, int Cars) Targets( List<Vector3> players )
	{
		if ( mount.PopCycle is not { } cycle ) return (PedCount * players.Count, CarCount * players.Count);
		int peds = 0, cars = 0;
		foreach ( var player in players )
		{
			var row = cycle.At( mount.ZoneTypeAt( ToGta( player ) ), Hour );
			peds += Math.Min( PedCount, (int)MathF.Round( row.Peds * Density ) );
			cars += Math.Min( CarCount, (int)MathF.Round( row.Cars * Density ) );
		}
		return (peds, cars);
	}

	/// <summary>
	/// Who the game would have walking about at a GTA-space point now: one of its population groups for the area
	/// (workers, business people, beach folk, ...), picked by the area's shares at this hour; or, on a gang's turf,
	/// that gang's members as often as the area's gang share says.
	/// </summary>
	IReadOnlyList<string> PedGroupAt( Vector3 gta )
	{
		if ( mount.PopCycle is not { } cycle ) return mount.Civilians;
		var row = cycle.At( mount.ZoneTypeAt( gta ), Hour );

		if ( GtaGangs.At( gta ) is { } gang && Random.Shared.Float( 100 ) < row.Gang * 0.6f && mount.PedsOfType( $"GANG{gang + 1}" ) is { Count: > 0 } members )
			return members;

		if ( PickShare( row.Shares ) is { } group && group < cycle.PedGroups.Count )
		{
			var models = cycle.PedGroups[group][mount.CityAt( gta )].Where( mount.HasPed ).ToList();
			if ( models.Count > 0 ) return models;
		}
		return mount.Civilians;
	}

	/// <summary>The cars of the population group the game would pick at a GTA-space point now (or a gang's, on its turf).</summary>
	IReadOnlyList<string> CarGroupAt( Vector3 gta )
	{
		if ( mount.PopCycle is not { } cycle ) return mount.TrafficCars;
		var row = cycle.At( mount.ZoneTypeAt( gta ), Hour );

		var group = GtaGangs.At( gta ) is { } gang && Random.Shared.Float( 100 ) < row.Gang * 0.4f ? PopCycleFile.Groups + gang : PickShare( row.Shares );
		if ( group is { } g && g < cycle.CarGroups.Count )
		{
			var models = cycle.CarGroups[g].Where( mount.IsTrafficCar ).ToList();
			if ( models.Count > 0 ) return models;
		}
		return mount.TrafficCars;
	}

	/// <summary>A group index, weighted by the shares (percentages that needn't add up to 100), or null if all are 0.</summary>
	static int? PickShare( float[] shares )
	{
		var total = shares.Sum();
		if ( total <= 0 ) return null;
		var at = Random.Shared.Float( total );
		for ( var i = 0; i < shares.Length; i++ )
		{
			at -= shares[i];
			if ( at < 0 ) return i;
		}
		return shares.Length - 1;
	}

	IReadOnlyList<string> WantedCars( Vector3 player ) => CarGroupAt( ToGta( player ) );

	readonly Dictionary<string, PrefabFile> prefabs = new();

	// Like the game's streaming: only a handful of ped and car models are about at once, and now and then one is
	// swapped for another. Making a model the first time stalls the frame, so a new one is made off to the side
	// and only used once it's ready, instead of every spawn picking from hundreds of them.
	readonly ModelPool pedPool = new( "npcs", 10 ), carPool = new( "vehicles", 7 );

	internal sealed class ModelPool( string kind, int size )
	{
		readonly List<string> ready = new();
		bool loading;
		TimeUntil nextSwap;

		public bool Any => ready.Count > 0;
		public string Pick() => Random.Shared.FromList( ready );
		public string Pick( IEnumerable<string> among ) => ready.Intersect( among, StringComparer.OrdinalIgnoreCase ).ToList() is { Count: > 0 } m ? Random.Shared.FromList( m ) : null;
		public string Path( string model ) => GtaSaMount.ResourcePath( $"entities/{kind}/gtasa_{model}", ".prefab" );

		/// <summary>Bring in one more model (or swap the oldest out) when it's time, from <paramref name="wanted"/>.</summary>
		public void Tick( GtaPopulation population, IReadOnlyList<string> wanted )
		{
			if ( loading || wanted.Count == 0 || (ready.Count >= size && !nextSwap) ) return;
			var fresh = wanted.Where( m => !ready.Contains( m, StringComparer.OrdinalIgnoreCase ) ).ToList();
			if ( fresh.Count == 0 ) return;
			_ = Load( population, Random.Shared.FromList( fresh ) );
		}

		async Task Load( GtaPopulation population, string model )
		{
			loading = true;
			try
			{
				// Made once out of sight, so the model, its textures and its materials exist before anyone sees it.
				var go = await population.Clone( Path( model ), new Transform( Vector3.Down * 100000 ) );
				if ( go.IsValid() ) go.DestroyImmediate();
				if ( go is null ) return;
				ready.Add( model );
				if ( ready.Count > size ) ready.RemoveAt( 0 );
				nextSwap = ready.Count >= size ? Random.Shared.Float( 15, 30 ) : 0.5f;
			}
			finally { loading = false; }
		}
	}

	/// <summary>The models the area around a player calls for, so they're in the pool when they're wanted.</summary>
	IReadOnlyList<string> WantedPeds( Vector3 player ) => PedGroupAt( ToGta( player ) );

	/// <summary>The mount builds its prefabs on first use, so they're loaded before they can be cloned.</summary>
	async Task<GameObject> Clone( string path, Transform at )
	{
		if ( !prefabs.TryGetValue( path, out var prefab ) )
		{
			prefab = await ResourceLibrary.LoadAsync<PrefabFile>( path );
			prefabs[path] = prefab;
		}

		if ( prefab is null || !this.IsValid() ) return null;
		var go = GameObject.Clone( prefab, at );
		// The mount's prefabs are made in memory, with no file behind them: networking can't refer to one, so it
		// failed to serialize every spawn. Cut loose, the object is sent as itself.
		go?.BreakFromPrefab();
		return go;
	}

	protected override void OnDestroy()
	{
		foreach ( var go in peds.Concat( cars ) )
			if ( go.IsValid() ) go.Destroy();
	}

	static void Cull( List<GameObject> list, List<Vector3> players, CameraComponent camera )
	{
		list.RemoveAll( go => !go.IsValid() );
		foreach ( var go in list.ToList() )
		{
			// A car a player has taken (got into, or jacked) stays theirs.
			var driver = go.GetComponent<GtaDriver>();
			if ( driver is { TakenByPlayer: true } ) { list.Remove( go ); continue; }

			var distance = players.Count == 0 ? float.MaxValue : players.Min( p => p.Distance( go.WorldPosition ) );
			var gone = distance > Gone * GtaConvert.Scale;

			// Traffic that gave up (wedged, burnt out, lost its driver) goes as soon as nobody's looking at it.
			if ( driver is { Abandoned: true } && distance > 40 * GtaConvert.Scale && !InView( camera, go.WorldPosition ) ) gone = true;

			if ( gone ) { list.Remove( go ); go.Destroy(); }
		}
	}

	TimeUntil nextSweep;

	/// <summary>
	/// People nobody keeps track of (drivers who got out, the pulled out and the scared off) cleared away once they're
	/// far from everyone, like the game does with anyone it isn't using.
	/// </summary>
	void SweepStrays( List<Vector3> players )
	{
		if ( !nextSweep ) return;
		nextSweep = 2;
		var gone = Gone * GtaConvert.Scale;
		foreach ( var ped in Scene.GetAllComponents<GtaPed>().ToList() )
		{
			if ( ped.IsSeated || peds.Contains( ped.GameObject ) ) continue;
			if ( players.Min( p => p.Distance( ped.WorldPosition ) ) > gone ) ped.GameObject.Destroy();
		}
	}

	static bool InView( CameraComponent camera, Vector3 at ) =>
		camera.IsValid() && Vector3.Dot( (at - camera.WorldPosition).Normal, camera.WorldRotation.Forward ) > 0.5f;

	/// <summary>A node at the right distance from a player, and out of sight if it's close enough to see.</summary>
	PathNetwork.Node PickNode( NodeGrid grid, Vector3 player )
	{
		var camera = Scene.Camera;
		var candidates = grid.Around( ToGta( player ), Inner, Outer ).ToList();
		for ( var tries = 0; tries < 12 && candidates.Count > 0; tries++ )
		{
			var node = Random.Shared.FromList( candidates );
			var world = ToWorld( node.Position );
			if ( camera.IsValid() && world.Distance( camera.WorldPosition ) < 130 * GtaConvert.Scale
				&& Vector3.Dot( (world - camera.WorldPosition).Normal, camera.WorldRotation.Forward ) > 0.4f )
				continue;
			// Busy streets fill up first, like the game's density on each node.
			if ( Random.Shared.Float() < node.Density * 0.25f ) continue;
			return node;
		}
		return null;
	}

	Vector3? Ground( Vector3 at )
	{
		var tr = Scene.Trace.Ray( at + Vector3.Up * 150, at + Vector3.Down * 300 ).WithoutTags( "player", "npc", "trigger", "debris" ).Run();
		return tr.Hit ? tr.HitPosition : null;
	}

	async void SpawnPed( Vector3 player )
	{
		var node = PickNode( footpaths, player );
		if ( node is null ) return;

		// Whoever the game would have here now, from the models in the pool (any of them if none fits).
		var model = pedPool.Pick( PedGroupAt( node.Position ) ) ?? pedPool.Pick();
		var side = Random.Shared.Float( -1, 1 ) * MathF.Max( node.Width, 1 ) * 0.5f;
		var start = ToWorld( node.Position ) + new Vector3( side, side, 0 ) * GtaConvert.Scale * 0.7f;
		if ( Ground( start ) is not { } ground ) return;

		var go = await Clone( pedPool.Path( model ), new Transform( ground ) );
		if ( !go.IsValid() ) return;

		var walker = go.AddComponent<GtaWalker>();
		walker.Begin( node );
		if ( Networking.IsActive ) go.NetworkSpawn();
		peds.Add( go );
	}

	async void SpawnCar( Vector3 player )
	{
		var node = PickNode( roads, player );
		if ( node is null ) return;

		var links = node.Links.Where( l => l.Lanes > 0 ).ToList();
		if ( links.Count == 0 ) return;
		var link = Random.Shared.FromList( links );

		var (position, forward) = GtaDriver.LanePoint( node, link, 0 );
		if ( Ground( position ) is not { } ground ) return;

		// Don't drop a car on top of another one.
		if ( Scene.Trace.Sphere( 150, ground + Vector3.Up * 80, ground + Vector3.Up * 81 ).WithAnyTags( "removable", "player", "npc" ).Run().Hit ) return;

		var model = carPool.Pick( CarGroupAt( node.Position ) ) ?? carPool.Pick();
		var go = await Clone( carPool.Path( model ),
			new Transform( ground + Vector3.Up * 30, Rotation.LookAt( forward.WithZ( 0 ) ) ) );
		if ( !go.IsValid() ) return;

		var driver = go.AddComponent<GtaDriver>();
		driver.Begin( node, link );
		go.AddComponent<GtaCarjack>();
		if ( Networking.IsActive ) go.NetworkSpawn();
		cars.Add( go );

		// A real ped at the wheel, working the car's own pedals and steering. Without Sandbox's car (or if the ped
		// can't sit), a stand-in in the sitting pose, and the car is steered by hand.
		var pedModel = pedPool.Pick();
		var ped = await Clone( pedPool.Path( pedModel ), new Transform( ground + Vector3.Up * 600 ) );
		if ( !go.IsValid() ) { ped?.Destroy(); return; }
		// Not inside the car's body even for a frame: physics would throw the two apart.
		foreach ( var c in ped?.GetComponentsInChildren<Collider>() ?? [] ) c.Enabled = false;
		var npc = ped?.GetComponent<GtaPed>();
		var chair = go.GetComponentInChildren<BaseChair>();
		if ( npc.IsValid() && chair.IsValid() && driver.HasPedals )
		{
			if ( Networking.IsActive ) ped.NetworkSpawn();
			if ( npc.EnterSeat( chair ) ) { driver.Driver = npc; return; }
		}
		ped?.Destroy();
		GtaDriver.SeatDriver( go, pedModel );
	}
}

/// <summary>Walks a ped from footpath node to footpath node, and runs off along them when something scares it.</summary>
public sealed class GtaWalker : Component
{
	PathNetwork.Node from, to;
	Vector3 offset;
	GtaPed ped;
	float walkSpeed = 55, runSpeed = 200;

	public void Begin( PathNetwork.Node node )
	{
		to = node;
		offset = new Vector3( Random.Shared.Float( -1, 1 ), Random.Shared.Float( -1, 1 ), 0 ) * MathF.Max( node.Width, 0.5f ) * 0.4f;
	}

	protected override void OnStart()
	{
		ped = GetComponent<GtaPed>();

		// Walk at the speed the ped's own walk cycle moves at, so the feet don't slide.
		if ( GetComponent<Sandbox.Npcs.Layers.NavigationLayer>() is { } nav )
		{
			walkSpeed = nav.WalkSpeed;
			runSpeed = nav.RunSpeed;
		}

		agent = GetComponent<NavMeshAgent>( true );
	}

	NavMeshAgent agent;

	protected override void OnUpdate()
	{
		if ( IsProxy || to is null || !ped.IsValid() ) return;
		if ( ped.Health <= 0 || ped.IsSeated ) { ped.PathVelocity = null; return; }

		// The game's footpaths do the steering. The navmesh agent would hold the ped where it last was (so it walks
		// on the spot), and the npc's own schedules switch it back on, so keep it off every frame.
		if ( agent.IsValid() && agent.Enabled ) agent.Enabled = false;

		var threat = ped.Threat;
		var speed = threat.IsValid() ? runSpeed : walkSpeed;

		// Someone in the way: wait for them rather than walking through.
		if ( threat is null && Blocked() ) speed = 0;

		var target = GtaPopulation.ToWorld( to.Position + offset );
		var flat = (target - WorldPosition).WithZ( 0 );
		if ( flat.Length < 30 ) { Next( threat ); return; }

		var step = flat.Normal * speed;
		var next = WorldPosition + step * Time.Delta;
		var tr = Scene.Trace.Ray( next + Vector3.Up * 40, next + Vector3.Down * 60 )
			.IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "player", "npc", "trigger", "debris" ).Run();
		if ( tr.Hit ) next = next.WithZ( tr.HitPosition.z );

		WorldPosition = next;
		if ( speed > 0 ) WorldRotation = Rotation.Slerp( WorldRotation, Rotation.LookAt( flat ), Time.Delta * 8 );
		ped.PathVelocity = step;
	}

	bool Blocked()
	{
		var forward = WorldRotation.Forward;
		var tr = Scene.Trace.Ray( WorldPosition + Vector3.Up * 40, WorldPosition + Vector3.Up * 40 + forward * 40 )
			.IgnoreGameObjectHierarchy( GameObject ).WithAnyTags( "player", "npc" ).Run();
		return tr.Hit;
	}

	/// <summary>On to a linked node: never straight back unless it's a dead end, and away from whatever scared us.</summary>
	void Next( GameObject threat )
	{
		var options = to.Links.Select( l => l.To ).Where( n => n != from ).ToList();
		if ( options.Count == 0 ) options = to.Links.Select( l => l.To ).ToList();
		if ( options.Count == 0 ) return;

		PathNetwork.Node pick;
		if ( threat.IsValid() )
		{
			var away = GtaPopulation.ToGta( threat.WorldPosition );
			pick = options.OrderByDescending( n => n.Position.Distance( away ) ).First();
		}
		else pick = Random.Shared.FromList( options );

		from = to;
		to = pick;
		offset = new Vector3( Random.Shared.Float( -1, 1 ), Random.Shared.Float( -1, 1 ), 0 ) * MathF.Max( pick.Width, 0.5f ) * 0.4f;
	}
}

/// <summary>
/// Drives a car along the game's roads, keeping to its lane: it slows for corners, stops for whatever is in front of
/// it and picks a way at every junction. It drives the car's own physics body, so the car can still be hit,
/// pushed and shot; once a player gets in, the car is theirs.
/// </summary>
public sealed class GtaDriver : Component
{
	const float LaneWidth = 5f; // metres
	const float CitySpeed = 13, HighwaySpeed = 24, CornerSpeed = 6, ChaseSpeed = 26; // metres a second

	public bool Abandoned { get; private set; }

	/// <summary>A player got in: the car's theirs now, and the population leaves it alone.</summary>
	public bool TakenByPlayer { get; private set; }

	/// <summary>Police: drive straight at this instead of following the roads, then get out and go after it on foot.</summary>
	public GameObject Chase { get; set; }

	/// <summary>The ped at the wheel, when it's a real one sat in the seat.</summary>
	public GtaPed Driver { get; set; }

	/// <summary>Sandbox's car: driven through its own controls, like a player would.</summary>
	public bool HasPedals => Pedals.Method is not null;

	(Component Car, MethodDescription Method) pedals;
	(Component Car, MethodDescription Method) Pedals
	{
		get
		{
			if ( pedals.Car.IsValid() ) return pedals;
			foreach ( var c in Components.GetAll() )
			{
				if ( c.GetType().Name != "FourWheelVehicle" ) continue;
				var method = Game.TypeLibrary.GetType( c.GetType() )?.Methods.FirstOrDefault( m => m.Name == "SetDriverInput" );
				if ( method is not null ) return pedals = (c, method);
			}
			return default;
		}
	}

	PathNetwork.Node from, to;
	PathNetwork.Link link;
	int lane;
	Rigidbody body;
	BaseChair seat;
	GameObject driver;
	float speed;
	Vector3 expected;
	TimeUntil resume;
	TimeSince blocked;
	bool blockedByPlayer;

	public void Begin( PathNetwork.Node node, PathNetwork.Link first )
	{
		from = node;
		link = first;
		to = first.To;
		lane = Random.Shared.Int( 0, Math.Max( first.Lanes, 1 ) - 1 );
	}

	/// <summary>Where a lane runs at a node, and which way, in world space. Cars drive on the right.</summary>
	internal static (Vector3 Position, Vector3 Forward) LanePoint( PathNetwork.Node at, PathNetwork.Link link, int lane )
	{
		var dir = (link.To.Position - at.Position).WithZ( 0 ).Normal;
		var right = new Vector3( dir.y, -dir.x, 0 );
		var oneWay = link.LanesBack == 0;
		var across = oneWay ? (lane - (link.Lanes - 1) * 0.5f) * LaneWidth : link.MedianWidth * 0.5f + (lane + 0.5f) * LaneWidth;
		var gta = at.Position + right * across;
		return (GtaPopulation.ToWorld( gta ), GtaPopulation.ToWorld( dir ) / GtaConvert.Scale);
	}

	/// <summary>Someone at the wheel: the game's sitting pose on a ped, in the driver's seat.</summary>
	internal static void SeatDriver( GameObject car, string ped )
	{
		var chair = car.GetComponentInChildren<BaseChair>();
		var model = Model.Load( GtaSaMount.ResourcePath( $"peds/{ped}", ".vmdl" ) );
		if ( chair?.SeatPosition is not { } seat || model is null || model.IsError ) return;

		var go = new GameObject( seat, true, "driver" ) { LocalPosition = Vector3.Up * 14 };
		var renderer = go.AddComponent<SkinnedModelRenderer>();
		renderer.Model = model;
		renderer.UseAnimGraph = true;
		go.AddComponent<GtaSittingPose>().Graph = GtaSaMount.ResourcePath( GtaSaMount.GraphPath( ped ), ".ag" );

		// Head and shoulders, for bullets through the windows.
		var hitbox = go.AddComponent<CapsuleCollider>();
		hitbox.Start = Vector3.Up * 20;
		hitbox.End = Vector3.Up * 38;
		hitbox.Radius = 9;
		go.AddComponent<GtaSeatedDriver>();
	}

	protected override void OnStart()
	{
		body = GetComponent<Rigidbody>();
		seat = GetComponentInChildren<BaseChair>();
		driver = seat?.SeatPosition?.Children.FirstOrDefault( c => c.Name == "driver" );
		speed = CitySpeed * 0.5f;
		stuckFor = 0;
		blocked = 0;
		if ( !Driver.IsValid() && GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = true;
	}

	protected override void OnDestroy()
	{
		// The car went (out of range, or removed): its driver goes with it. The seat may already have put them
		// out as it went, which left them hanging in the air where the car was; whoever is still by the car goes too.
		if ( !Driver.IsValid() ) return;
		var stillHere = Driver.IsSeated ? Driver.Seat == seat : Driver.WorldPosition.Distance( WorldPosition ) < 400;
		if ( stillHere ) Driver.GameObject.Destroy();
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;
		if ( seat.IsValid() && seat.GetOccupant().IsValid() ) TakenByPlayer = true;
		if ( Abandoned || !body.IsValid() || to is null ) return;

		// A player got in, or the driver is gone (pulled out, killed): the AI is out of a job.
		var realDriver = Driver.IsValid() && Driver.IsSeated && Driver.Seat == seat;
		var playerIn = seat.IsValid() && seat.GetOccupant().IsValid();
		if ( playerIn || (Driver is not null && !realDriver) )
		{
			Abandoned = true;
			TakenByPlayer = playerIn;
			if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = false;
			if ( driver.IsValid() ) driver.Destroy();
			return;
		}

		if ( realDriver && HasPedals )
		{
			// Sirens on while chasing (the engine has to be running first, so keep asking).
			if ( Chase.IsValid() ) GetComponent<GtaVehicleAudio>()?.SirenOn( true );
			// Police take the roads toward you, and only cut straight across once you're close.
			if ( Chase.IsValid() && Chase.WorldPosition.Distance( WorldPosition ) < 45 * GtaConvert.Scale ) DriveAt( Chase );
			else DriveWithPedals();
			return;
		}

		// Hit hard (another car, an explosion): let the physics play out for a moment before driving on.
		var velocity = body.Velocity;
		if ( (velocity - expected).WithZ( 0 ).Length > 6 * GtaConvert.Scale ) resume = 2;
		if ( !resume ) { expected = velocity; return; }

		var (target, _) = LanePoint( to, NextLinkPreview() ?? link, lane );
		var (_, segment) = LanePoint( from, link, lane );
		var toTarget = (target - WorldPosition).WithZ( 0 );

		// Past the node (or close to it): on to the next road.
		if ( toTarget.Length < 5 * GtaConvert.Scale || Vector3.Dot( toTarget, segment ) < 0 )
		{
			Advance();
			return;
		}

		var wanted = (to.Highway && from.Highway ? HighwaySpeed : CitySpeed) * GtaConvert.Scale;

		// Slow down for a sharp turn at the next node.
		if ( NextLinkPreview() is { } next )
		{
			var turn = Vector3.Dot( segment, LanePoint( to, next, lane ).Forward );
			if ( turn < 0.85f && toTarget.Length < 25 * GtaConvert.Scale ) wanted = MathF.Min( wanted, CornerSpeed * GtaConvert.Scale );
		}

		if ( JunctionLimit( toTarget.Length ) is { } yieldSpeed ) wanted = MathF.Min( wanted, yieldSpeed );

		// Something ahead: ease off, stop short of it, and lean on the horn if it won't move.
		var ahead = Obstacle( MathF.Max( speed * 1.4f, 6 * GtaConvert.Scale ) );
		if ( ahead is { } distance )
		{
			wanted = MathF.Min( wanted, MathF.Max( 0, distance - 4 * GtaConvert.Scale ) * 1.2f );
			// Stood in front of: a couple of seconds' patience, then the horn, again and again.
			if ( blocked > (blockedByPlayer ? 1.5f : 4f) && GetComponent<GtaVehicleAudio>() is { } audio )
			{
				audio.Honk( Random.Shared.Float( 0.3f, 0.9f ) );
				blocked = Random.Shared.Float( -1.5f, 0 );
			}
		}
		else blocked = 0;

		speed = MathX.Approach( speed, wanted, (wanted < speed ? 9 : 3) * GtaConvert.Scale * Time.Delta );

		// Steer toward a point a little ahead along the lane.
		var heading = toTarget.Normal;
		var forward = WorldRotation.Forward.WithZ( 0 ).Normal;
		var yawError = Vector3.Dot( Vector3.Cross( forward, heading ), Vector3.Up );
		var angular = body.AngularVelocity;
		body.AngularVelocity = angular.WithZ( Math.Clamp( yawError * 3f, -1.2f, 1.2f ) * MathF.Min( 1, speed / (3 * GtaConvert.Scale) + 0.3f ) );

		var drive = forward * speed;
		body.Velocity = drive.WithZ( velocity.z );
		expected = body.Velocity;
	}

	TimeSince stuckFor;

	/// <summary>
	/// The same route-following as below, but through the car's accelerator, brake and steering wheel, so the
	/// car's own physics, tyres, sounds and damage all behave as when a player drives it.
	/// </summary>
	void DriveWithPedals()
	{
		var forward = WorldRotation.Forward.WithZ( 0 ).Normal;
		var forwardSpeed = Vector3.Dot( body.Velocity, forward );

		var (target, _) = LanePoint( to, NextLinkPreview() ?? link, lane );
		var (_, segment) = LanePoint( from, link, lane );
		var toTarget = (target - WorldPosition).WithZ( 0 );

		if ( toTarget.Length < 6 * GtaConvert.Scale || Vector3.Dot( toTarget, segment ) < 0 )
		{
			Advance();
			return;
		}

		var chasing = Chase.IsValid();
		var wanted = (chasing ? ChaseSpeed : to.Highway && from.Highway ? HighwaySpeed : CitySpeed) * GtaConvert.Scale;
		if ( NextLinkPreview() is { } next )
		{
			var turn = Vector3.Dot( segment, LanePoint( to, next, lane ).Forward );
			if ( turn < 0.85f && toTarget.Length < (chasing ? 40 : 30) * GtaConvert.Scale ) wanted = MathF.Min( wanted, (chasing ? 9 : CornerSpeed) * GtaConvert.Scale );
		}

		if ( !chasing && JunctionLimit( toTarget.Length ) is { } yieldSpeed ) wanted = MathF.Min( wanted, yieldSpeed );

		var ahead = Obstacle( MathF.Max( MathF.Abs( forwardSpeed ) * 1.6f, 8 * GtaConvert.Scale ) );
		if ( ahead is { } distance )
		{
			// Police with the siren on push through rather than queue.
			wanted = MathF.Min( wanted, MathF.Max( chasing ? 4 * GtaConvert.Scale : 0, distance - 4 * GtaConvert.Scale ) * 1.2f );
			if ( blocked > (blockedByPlayer ? 1.5f : 4f) && GetComponent<GtaVehicleAudio>() is { } audio )
			{
				audio.Honk( Random.Shared.Float( 0.3f, 0.9f ) );
				blocked = Random.Shared.Float( -1.5f, 0 );
			}
		}
		else blocked = 0;

		// Aim at the lane a little ahead of the car rather than at the node, so it holds its lane on long roads.
		var along = Vector3.Dot( WorldPosition - LanePoint( from, link, lane ).Position, segment );
		var lookAhead = LanePoint( from, link, lane ).Position + segment * (along + MathF.Max( 8 * GtaConvert.Scale, MathF.Abs( forwardSpeed ) * 0.8f ));
		var aim = Vector3.Dot( toTarget, segment ) < 12 * GtaConvert.Scale ? target : lookAhead;
		var heading = (aim - WorldPosition).WithZ( 0 ).Normal;
		var yawError = MathF.Atan2( Vector3.Dot( Vector3.Cross( forward, heading ), Vector3.Up ), Vector3.Dot( forward, heading ) );
		var steering = Math.Clamp( -yawError * 2.2f, -1, 1 );

		float throttle = 0, brake = 0;
		var handbrake = false;
		var error = wanted - forwardSpeed;
		if ( wanted < 0.5f * GtaConvert.Scale && MathF.Abs( forwardSpeed ) < 1 * GtaConvert.Scale ) handbrake = true;
		else if ( error > 0 ) throttle = Math.Clamp( error / (4 * GtaConvert.Scale), 0.15f, 1 ) * (MathF.Abs( yawError ) > 0.6f ? 0.5f : 1);
		else if ( error < -1.5f * GtaConvert.Scale && forwardSpeed > 0 ) brake = Math.Clamp( -error / (5 * GtaConvert.Scale), 0.2f, 1 );

		// Wedged against something it doesn't see (a kerb, a lamp post): give up on this car after a while.
		if ( wanted > 2 * GtaConvert.Scale && forwardSpeed < 0.5f * GtaConvert.Scale && (ahead is null || chasing) )
		{
			if ( chasing && stuckFor > 4 ) { GetOut( Chase ); return; }
			if ( stuckFor > 12 ) Abandoned = true;
		}
		else stuckFor = 0;

		Pedals.Method.Invoke( Pedals.Car, [throttle, brake, steering, handbrake, false] );
	}

	TimeUntil reversing;
	TimeSince notMoving;

	/// <summary>Police driving: flat out at the target, round whatever's in the way, then out of the car when close.</summary>
	void DriveAt( GameObject target )
	{
		var forward = WorldRotation.Forward.WithZ( 0 ).Normal;
		var forwardSpeed = Vector3.Dot( body.Velocity, forward );
		var toTarget = (target.WorldPosition - WorldPosition).WithZ( 0 );
		var distance = toTarget.Length;

		if ( distance < 14 * GtaConvert.Scale && MathF.Abs( forwardSpeed ) < 3 * GtaConvert.Scale )
		{
			GetOut( target );
			return;
		}

		var heading = toTarget.Normal;
		var yawError = MathF.Atan2( Vector3.Dot( Vector3.Cross( forward, heading ), Vector3.Up ), Vector3.Dot( forward, heading ) );
		var wanted = Math.Clamp( (distance - 10 * GtaConvert.Scale) * 0.9f, 0, 32 * GtaConvert.Scale );
		if ( MathF.Abs( yawError ) > 1 ) wanted = MathF.Min( wanted, 9 * GtaConvert.Scale );
		if ( Obstacle( MathF.Max( MathF.Abs( forwardSpeed ) * 1.2f, 6 * GtaConvert.Scale ) ) is { } ahead && !blockedByPlayer )
			wanted = MathF.Min( wanted, MathF.Max( 3 * GtaConvert.Scale, ahead * 0.8f ) );

		// Up against something: back off for a moment, steering the other way.
		if ( wanted > 2 * GtaConvert.Scale && MathF.Abs( forwardSpeed ) < 1 * GtaConvert.Scale ) { if ( notMoving > 1.5f ) { reversing = 1.5f; notMoving = 0; } }
		else notMoving = 0;

		var steering = Math.Clamp( -yawError * 2.5f, -1, 1 );
		if ( !reversing )
		{
			Pedals.Method.Invoke( Pedals.Car, [0f, 1f, -steering, false, false] );
			return;
		}

		float throttle = 0, brake = 0;
		var error = wanted - forwardSpeed;
		if ( error > 0 ) throttle = Math.Clamp( error / (4 * GtaConvert.Scale), 0.2f, 1 );
		else if ( forwardSpeed > 1 * GtaConvert.Scale ) brake = Math.Clamp( -error / (5 * GtaConvert.Scale), 0.3f, 1 );
		Pedals.Method.Invoke( Pedals.Car, [throttle, brake, steering, wanted < 0.5f && MathF.Abs( forwardSpeed ) < 1, wanted > 20 * GtaConvert.Scale] );
	}

	void GetOut( GameObject target )
	{
		Chase = null;
		Pedals.Method.Invoke( Pedals.Car, [0f, 0f, 0f, true, false] );
		if ( !Driver.IsValid() ) return;
		var exit = seat?.ExitPoints?.Where( e => e.IsValid() ).OrderBy( e => e.WorldPosition.Distance( WorldPosition + WorldRotation.Left * 200 ) ).FirstOrDefault();
		var ped = Driver;
		ped.ExitSeat( exit?.WorldPosition );
		GtaPed.Solid( ped.GameObject );
		ped.Pursue = target;
	}

	PathNetwork.Link pending;

	/// <summary>The road after this one, picked ahead of time so the car can slow down for it.</summary>
	PathNetwork.Link NextLinkPreview()
	{
		if ( pending is not null ) return pending;

		var options = to.Links.Where( l => l.Lanes > 0 && l.To != from && !l.To.Boats && !l.To.EmergencyOnly ).ToList();
		if ( options.Count == 0 ) options = to.Links.Where( l => l.Lanes > 0 ).ToList();
		if ( options.Count == 0 ) return null;

		// Police: whichever road heads most toward who they're after.
		if ( Chase.IsValid() )
		{
			// Turning back the way it came is allowed, but only when everything else leads away.
			var toward = (GtaPopulation.ToGta( Chase.WorldPosition ) - to.Position).WithZ( 0 ).Normal;
			var all = to.Links.Where( l => l.Lanes > 0 && !l.To.Boats ).ToList();
			return pending = all.OrderByDescending( l => Vector3.Dot( toward, (l.To.Position - to.Position).WithZ( 0 ).Normal ) - (l.To == from ? 1.2f : 0) ).First();
		}

		// Mostly carry on roughly straight; turn now and then.
		var dir = (to.Position - from.Position).WithZ( 0 ).Normal;
		var weighted = options.Select( l => (l, w: 0.3f + MathF.Max( 0, Vector3.Dot( dir, (l.To.Position - to.Position).WithZ( 0 ).Normal ) ) * 2) ).ToList();
		var roll = Random.Shared.Float( 0, weighted.Sum( x => x.w ) );
		foreach ( var (l, w) in weighted )
		{
			roll -= w;
			if ( roll <= 0 ) return pending = l;
		}
		return pending = weighted[^1].l;
	}

	void Advance()
	{
		var next = NextLinkPreview();
		pending = null;
		if ( next is null ) { Abandoned = true; return; }

		from = to;
		link = next;
		to = next.To;
		lane = Math.Clamp( lane, 0, Math.Max( next.Lanes, 1 ) - 1 );
	}

	TimeSince waitingAtJunction;

	/// <summary>
	/// Taking turns at junctions: coming up to one, a car waits short of it while another car is already in it, or
	/// is nearer to it and heading in. After a few seconds' wait it goes anyway, so nobody sits there forever.
	/// Returns the most speed that leaves room to stop, or null when it's clear.
	/// </summary>
	float? JunctionLimit( float toNode )
	{
		if ( to is null || to.Links.Count <= 2 || toNode > 22 * GtaConvert.Scale ) { waitingAtJunction = 0; return null; }
		var centre = GtaPopulation.ToWorld( to.Position );
		var mine = WorldPosition.WithZ( 0 ).Distance( centre.WithZ( 0 ) );
		if ( mine < 9 * GtaConvert.Scale || waitingAtJunction > 4 ) return null; // in it already, or waited long enough

		foreach ( var other in Scene.GetAllComponents<GtaDriver>() )
		{
			if ( other == this || other.Abandoned || !other.body.IsValid() ) continue;
			var theirs = other.WorldPosition.WithZ( 0 ).Distance( centre.WithZ( 0 ) );
			if ( theirs > 22 * GtaConvert.Scale ) continue;
			var moving = other.body.Velocity.Length > 2 * GtaConvert.Scale;
			var inside = theirs < 9 * GtaConvert.Scale && moving;
			var aheadOfMe = other.to == to && theirs < mine && Vector3.Dot( other.WorldRotation.Forward, WorldRotation.Forward ) < 0.7f;
			// Someone in the same lane in front isn't crossing: the following check handles them.
			if ( !inside && !aheadOfMe ) continue;
			return MathF.Max( 0, mine - 12 * GtaConvert.Scale ) * 1.0f;
		}
		waitingAtJunction = 0;
		return null;
	}

	/// <summary>Distance to whatever is in front of the car within <paramref name="range"/>, or null.</summary>
	float? Obstacle( float range )
	{
		var bounds = GetComponent<ModelRenderer>()?.Model?.Bounds ?? new BBox( -100, 100 );
		var nose = WorldTransform.PointToWorld( new Vector3( bounds.Maxs.x + 10, 0, 40 ) );
		var forward = WorldRotation.Forward;
		// Only what moves: other cars, players and people. The road and the kerbs are the lane's business.
		var tr = Scene.Trace.Ray( nose, nose + forward * range ).Radius( 24 )
			.IgnoreGameObjectHierarchy( GameObject ).WithAnyTags( "removable", "npc" ).Run();
		float? nearest = tr.Hit ? tr.Distance : null;
		blockedByPlayer = false;

		// Other cars in a widening cone ahead: the ray misses a car round a gentle bend or half in the lane.
		var myHalf = MathF.Max( bounds.Size.y * 0.5f, 40 );
		foreach ( var car in Scene.GetAllComponents<GtaCarDamage>() )
		{
			if ( car.GameObject == GameObject ) continue;
			var offset = car.WorldPosition - nose;
			var along = Vector3.Dot( offset, forward );
			if ( along < -60 || along > range ) continue;
			var lateral = MathF.Abs( Vector3.Dot( offset, WorldRotation.Right ) );
			if ( lateral > myHalf + 60 + along * 0.12f || MathF.Abs( offset.z ) > 200 ) continue;
			var d = MathF.Max( along - 90, 0 ); // to its near end, roughly
			if ( nearest is null || d < nearest ) nearest = d;
		}

		// Players have no collider to trace against (the controller moves without one), so look for them directly.
		var halfWidth = MathF.Max( bounds.Size.y * 0.5f, 40 ) + 20;
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			var offset = player.WorldPosition - nose;
			var along = Vector3.Dot( offset, forward );
			if ( along < -40 || along > range ) continue;
			if ( MathF.Abs( Vector3.Dot( offset, WorldRotation.Right ) ) > halfWidth || MathF.Abs( offset.z ) > 120 ) continue;
			var d = MathF.Max( along, 0 );
			if ( nearest is null || d < nearest ) { nearest = d; blockedByPlayer = true; }
		}
		return nearest;
	}
}

/// <summary>Keeps a ped model in the game's car sitting pose (on every client: anim graph parameters aren't networked).</summary>
public sealed class GtaSittingPose : Component
{
	[Property] public string Graph { get; set; }

	protected override void OnStart()
	{
		if ( GetComponent<SkinnedModelRenderer>() is { } r && !string.IsNullOrEmpty( Graph ) )
			r.Animation.Graph = Sandbox.Animation.Graph.Load( Graph );
	}

	protected override void OnUpdate()
	{
		if ( GetComponent<SkinnedModelRenderer>() is { Animation.IsValid: true } r )
			r.Animation.Parameters.Set( PedGraphLoader.Seated, true );
	}
}

/// <summary>
/// Pulling a driver out of their car, like the game's carjack: press Use on a car someone else is driving and they're
/// dragged out and thrown down, then you're in their seat.
/// </summary>
public sealed class GtaCarjack : Component
{
	TimeSince sinceJack = 10;

	protected override void OnUpdate()
	{
		if ( !Input.Pressed( "use" ) || sinceJack < 2 ) return;
		var me = Scene.GetAllComponents<PlayerController>().FirstOrDefault( p => !p.IsProxy );
		if ( !me.IsValid() || me.WorldPosition.Distance( WorldPosition ) > 300 ) return;

		var chair = GetComponentInChildren<BaseChair>();
		if ( !chair.IsValid() || chair.GetOccupant().IsValid() || !chair.GetOccupant<Sandbox.Npcs.BaseNpc>().IsValid() ) return;

		// Looking at this car.
		var camera = Scene.Camera;
		if ( !camera.IsValid() ) return;
		var tr = Scene.Trace.Ray( camera.WorldPosition, camera.WorldPosition + camera.WorldRotation.Forward * 600 ).IgnoreGameObjectHierarchy( me.GameObject ).Run();
		if ( !tr.Hit || tr.GameObject?.Root != GameObject.Root ) return;

		sinceJack = 0;
		Jack( me.GameObject );
	}

	[Rpc.Host]
	public async void Jack( GameObject player )
	{
		var chair = GetComponentInChildren<BaseChair>();
		var npc = chair?.GetOccupant<Sandbox.Npcs.BaseNpc>();
		var controller = player?.GetComponent<PlayerController>();
		if ( !npc.IsValid() || !controller.IsValid() ) return;

		if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = false;
		var body = Scene.GetAllComponents<GtaPlayerBody>().FirstOrDefault( b => b.Controller == controller );

		if ( npc is GtaPed ped && body.IsValid() && chair.SeatPosition.IsValid() )
		{
			// The game's carjack: the player opens the driver's door and hauls them out onto the road, then gets in.
			var door = GtaPlayerBody.DoorOf( chair );
			body.PullOut( chair );
			ped.DraggedOut( chair, door.WithPosition( door.Position + Vector3.Up * 8 ), player );
			if ( GetComponent<Rigidbody>() is { } car ) car.Velocity = car.Velocity.WithX( 0 ).WithY( 0 );
			await Task.DelaySeconds( PedGraphLoader.PullOutSeconds );
		}
		else
		{
			// Out of the door on the player's side, and down on the road.
			var exit = chair.ExitPoints?.Where( e => e.IsValid() ).OrderBy( e => e.WorldPosition.Distance( player.WorldPosition ) ).FirstOrDefault();
			npc.ExitSeat( exit?.WorldPosition );
			GtaPed.Solid( npc.GameObject );
			var away = ((exit?.WorldPosition ?? npc.WorldPosition) - WorldPosition).WithZ( 0 ).Normal;
			npc.Launch( away * 250 + Vector3.Up * 120 );
			if ( npc is GtaPed other ) other.Jacked( player );
			await Task.DelaySeconds( 0.5f );
		}

		if ( chair.IsValid() && controller.IsValid() && !chair.IsOccupied ) chair.Sit( controller );
	}
}
