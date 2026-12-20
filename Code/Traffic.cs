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
	[ConVar( "gtasa_peds", Saved = true, Help = "How many people walk around near each player on San Andreas maps (0 for none)." )]
	public static int PedCount { get; set; } = 18;

	[ConVar( "gtasa_traffic", Saved = true, Help = "How many cars drive around near each player on San Andreas maps (0 for none)." )]
	public static int CarCount { get; set; } = 12;

	const float Inner = 70, Outer = 170, Gone = 230; // metres

	internal static Vector3 ToWorld( Vector3 gta ) => new Vector3( gta.y, -gta.x, gta.z ) * GtaConvert.Scale;
	internal static Vector3 ToGta( Vector3 world ) => new Vector3( -world.y, world.x, world.z ) / GtaConvert.Scale;

	readonly List<GameObject> peds = new();
	readonly List<GameObject> cars = new();
	NodeGrid roads, footpaths;
	GtaSaMount mount;
	TimeUntil nextTick;

	protected override void OnStart()
	{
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

		var players = Scene.GetAllComponents<PlayerController>().Select( p => p.WorldPosition ).ToList();
		Cull( peds, players );
		Cull( cars, players );
		if ( players.Count == 0 ) return;

		if ( spawning ) return;
		var anchor = Random.Shared.FromList( players );
		if ( peds.Count < PedCount * players.Count && mount.Civilians.Count > 0 ) SpawnPed( anchor );
		else if ( cars.Count < CarCount * players.Count && mount.TrafficCars.Count > 0 ) SpawnCar( anchor );
	}

	bool spawning;
	readonly Dictionary<string, PrefabFile> prefabs = new();

	/// <summary>The mount builds its prefabs on first use, so they're loaded before they can be cloned.</summary>
	async Task<GameObject> Clone( string path, Transform at )
	{
		if ( !prefabs.TryGetValue( path, out var prefab ) )
		{
			spawning = true;
			try { prefab = await ResourceLibrary.LoadAsync<PrefabFile>( path ); }
			finally { spawning = false; }
			prefabs[path] = prefab;
		}

		return prefab is null || !this.IsValid() ? null : GameObject.Clone( prefab, at );
	}

	protected override void OnDestroy()
	{
		foreach ( var go in peds.Concat( cars ) )
			if ( go.IsValid() ) go.Destroy();
	}

	static void Cull( List<GameObject> list, List<Vector3> players )
	{
		list.RemoveAll( go => !go.IsValid() );
		foreach ( var go in list.ToList() )
		{
			// Anything a player has taken over (a car they got into) stays theirs.
			if ( go.GetComponent<GtaDriver>() is { Abandoned: true } ) { list.Remove( go ); continue; }

			var near = players.Any( p => p.Distance( go.WorldPosition ) < Gone * GtaConvert.Scale );
			if ( !near ) { list.Remove( go ); go.Destroy(); }
		}
	}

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

		// In a gang's turf, most of the people about are its members.
		var model = Random.Shared.FromList( mount.Civilians );
		if ( GtaGangs.At( node.Position ) is { } gang && Random.Shared.Float() < 0.6f && mount.PedsOfType( $"GANG{gang + 1}" ) is { Count: > 0 } members )
			model = Random.Shared.FromList( members );
		var side = Random.Shared.Float( -1, 1 ) * MathF.Max( node.Width, 1 ) * 0.5f;
		var start = ToWorld( node.Position ) + new Vector3( side, side, 0 ) * GtaConvert.Scale * 0.7f;
		if ( Ground( start ) is not { } ground ) return;

		var go = await Clone( GtaSaMount.ResourcePath( $"entities/npcs/gtasa_{model}", ".prefab" ), new Transform( ground ) );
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

		var model = Random.Shared.FromList( mount.TrafficCars );
		var go = await Clone( GtaSaMount.ResourcePath( $"entities/vehicles/gtasa_{model}", ".prefab" ),
			new Transform( ground + Vector3.Up * 30, Rotation.LookAt( forward.WithZ( 0 ) ) ) );
		if ( !go.IsValid() ) return;

		var driver = go.AddComponent<GtaDriver>();
		driver.Begin( node, link );
		GtaDriver.SeatDriver( go, Random.Shared.FromList( mount.Civilians ) );
		if ( Networking.IsActive ) go.NetworkSpawn();
		cars.Add( go );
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

		// The game's footpaths do the steering; the navmesh agent would fight it.
		if ( GetComponent<NavMeshAgent>() is { } agent ) agent.Enabled = false;
	}

	protected override void OnUpdate()
	{
		if ( IsProxy || to is null || !ped.IsValid() ) return;
		if ( ped.Health <= 0 || ped.IsSeated ) { ped.PathVelocity = null; return; }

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
	const float CitySpeed = 13, HighwaySpeed = 24, CornerSpeed = 6; // metres a second

	public bool Abandoned { get; private set; }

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

		var go = new GameObject( seat, true, "driver" ) { LocalPosition = Vector3.Up * 6 };
		var renderer = go.AddComponent<SkinnedModelRenderer>();
		renderer.Model = model;
		renderer.UseAnimGraph = true;
		go.AddComponent<GtaSittingPose>().Graph = GtaSaMount.ResourcePath( GtaSaMount.GraphPath( ped ), ".ag" );
	}

	protected override void OnStart()
	{
		body = GetComponent<Rigidbody>();
		seat = GetComponentInChildren<BaseChair>();
		driver = seat?.SeatPosition?.Children.FirstOrDefault( c => c.Name == "driver" );
		speed = CitySpeed * 0.5f;
		if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = true;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || Abandoned || !body.IsValid() || to is null ) return;

		// A player got in: the AI driver is out of a job.
		if ( seat.IsValid() && seat.GetOccupant().IsValid() )
		{
			Abandoned = true;
			if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = false;
			if ( driver.IsValid() ) driver.Destroy();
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

		// Something ahead: ease off, stop short of it, and lean on the horn if it won't move.
		var ahead = Obstacle( MathF.Max( speed * 1.4f, 6 * GtaConvert.Scale ) );
		if ( ahead is { } distance )
		{
			wanted = MathF.Min( wanted, MathF.Max( 0, distance - 4 * GtaConvert.Scale ) * 1.2f );
			if ( blocked > 4 && GetComponent<GtaVehicleAudio>() is { } audio ) { audio.Honk( 0.4f ); blocked = 0; }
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

	PathNetwork.Link pending;

	/// <summary>The road after this one, picked ahead of time so the car can slow down for it.</summary>
	PathNetwork.Link NextLinkPreview()
	{
		if ( pending is not null ) return pending;

		var options = to.Links.Where( l => l.Lanes > 0 && l.To != from && !l.To.Boats && !l.To.EmergencyOnly ).ToList();
		if ( options.Count == 0 ) options = to.Links.Where( l => l.Lanes > 0 ).ToList();
		if ( options.Count == 0 ) return null;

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

	/// <summary>Distance to whatever is in front of the car within <paramref name="range"/>, or null.</summary>
	float? Obstacle( float range )
	{
		var bounds = GetComponent<ModelRenderer>()?.Model?.Bounds ?? new BBox( -100, 100 );
		var nose = WorldTransform.PointToWorld( new Vector3( bounds.Maxs.x + 10, 0, 40 ) );
		var forward = WorldRotation.Forward;
		// Only what moves: other cars, players and people. The road and the kerbs are the lane's business.
		var tr = Scene.Trace.Ray( nose, nose + forward * range ).Radius( 24 )
			.IgnoreGameObjectHierarchy( GameObject ).WithAnyTags( "removable", "player", "npc" ).Run();
		return tr.Hit ? tr.Distance : null;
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
