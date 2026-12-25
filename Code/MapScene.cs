using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// San Andreas as a playable scene: every placed object from the .ipl files, merged into 500 m chunks
/// (one render model and one static collision model per chunk), the game's own collision from the .col
/// files, water from water.dat, a sun and sky, and a spawn point.
///
/// Registered as maps/san_andreas (everything) and one scene per region (maps/los_santos, ...).
/// </summary>
internal sealed class MapSceneLoader( string region ) : SceneLoader<GtaSaMount>
{
	public static readonly (string Path, string Title, string Region, RwVec3 Spawn)[] Maps =
	[
		("maps/san_andreas", "San Andreas", null, new RwVec3( 2495f, -1687f, 14.5f )),
		("maps/los_santos", "Los Santos", "la", new RwVec3( 2495f, -1687f, 14.5f )),
		("maps/san_fierro", "San Fierro", "sf", new RwVec3( -2027f, 179f, 30f )),
		("maps/las_venturas", "Las Venturas", "vegas", new RwVec3( 2040f, 1340f, 12f )),
		("maps/countryside", "Countryside", "country", new RwVec3( 2290f, 90f, 28f )),
	];

	/// <summary>
	/// The models the scene was built with. The built scene refers to them by name only, so something has to
	/// hold on to them, or they can be collected and parts of the map go missing. The engine keeps the built
	/// scene and loads it again without rebuilding it, so they're kept for as long as the mount is loaded: letting
	/// go of them when the scene unloaded left holes (buildings, the water, whole chunks) on the next load.
	/// </summary>
	readonly List<Model> _models = new();

	protected override void BuildScene()
	{
		var map = Maps.First( m => m.Region == region );
		_models.Clear();
		new MapBuilder( Host, Path, region, _models ).Build( map.Spawn );
	}

	/// <summary>
	/// The built scene names its chunk and water models as files under the scene's own path. Loaded a second time
	/// (the engine keeps the built scene), it looks them up by those names, so answer with the models it was built
	/// with; otherwise every chunk comes up missing.
	/// </summary>
	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		var model = _models.FirstOrDefault( m => m.IsValid() && (m.Name == name || m.Name.EndsWith( "/" + name, StringComparison.OrdinalIgnoreCase )) );
		if ( model is null ) return base.ResolveChild( name, out type );

		type = ResourceType.Model;
		return new BuiltModel( model );
	}

	sealed class BuiltModel( Model model ) : ResourceLoader<GtaSaMount>
	{
		protected override object Load() => model;
	}
}

internal sealed class MapBuilder( GtaSaMount host, string resourcePath, string region, List<Model> keep )
{
	const float ChunkSize = 500f; // metres

	sealed class Bucket
	{
		public List<GtaVertex> Vertices = new();
		public List<int> Indices = new();
	}

	sealed class Chunk
	{
		public Dictionary<Material, Bucket> Buckets = new();
		public List<Vector3> CollisionVertices = new();
		public List<int> CollisionIndices = new();
	}

	readonly Dictionary<string, ModelGeometry> _geometry = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Chunks by grid cell and the hours their objects show (0, 0 for always).</summary>
	readonly Dictionary<(int X, int Y, int On, int Off), Chunk> _chunks = new();

	public void Build( RwVec3 spawn )
	{
		var instances = host.Placements( region );
		Log.Info( $"[gtasa] Building {region ?? "all of San Andreas"}: {instances.Count} objects" );

		foreach ( var inst in instances )
			AddInstance( inst );

		var root = new GameObject( true, "san_andreas" ) { IsStatic = true };

		// No jump and drop links in the navmesh: over a map this size that's some 150,000 objects, nobody here
		// jumps between ledges, and getting rid of them afterwards only makes the navmesh put them all back (a
		// half-second freeze each time). Set before the navmesh is first generated, it never makes them.
		if ( root.Scene?.NavMesh is { } nav ) nav.GenerateLinks = false;
		var built = 0;
		foreach ( var ((cx, cy, on, off), chunk) in _chunks )
		{
			var timed = on != off;
			var go = CreateChunk( root, timed ? $"chunk_{cx}_{cy}_hours_{on}_{off}" : $"chunk_{cx}_{cy}", chunk );
			if ( timed )
			{
				var t = go.AddComponent<GtaTimedObject>();
				t.On = on;
				t.Off = off;
			}
			built++;
		}

		CreateWater( root );
		CreateLighting( root );

		var spawnPoint = new GameObject( root, true, "spawn" );
		spawnPoint.WorldPosition = GtaConvert.Position( spawn );
		spawnPoint.AddComponent<SpawnPoint>();

		_geometry.Clear();
		Log.Info( $"[gtasa] Map ready: {built} chunks" );
	}

	/// <summary>Some placements (an interior) built on their own, the way the map's chunks are, under a new object.</summary>
	public GameObject BuildPart( string name, IEnumerable<(IplInstance Inst, IdeFile.ModelDef Def)> placements )
	{
		foreach ( var placed in placements ) AddInstance( placed );
		var root = new GameObject( true, name );
		foreach ( var ((cx, cy, on, off), chunk) in _chunks )
			CreateChunk( root, $"{name}_{cx}_{cy}_{on}_{off}", chunk );
		foreach ( var (inst, def) in Loose ) GtaProps.Create( root, host, inst, def );
		Loose.Clear();
		_chunks.Clear();
		_geometry.Clear();
		return root;
	}

	ModelGeometry Geometry( IdeFile.ModelDef def )
	{
		if ( _geometry.TryGetValue( def.Model, out var cached ) ) return cached;

		ModelGeometry geometry = null;
		if ( host.TryGetContent( $"{def.Model}.dff", out var source ) )
		{
			try
			{
				geometry = ModelGeometry.Build( host, DffFile.Parse( host.Read( source ) ), def.Txd, def );
			}
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] {def.Model}: {e.Message}" );
			}
		}

		_geometry[def.Model] = geometry;
		return geometry;
	}

	/// <summary>Props that can be knocked over or broken: placed on their own (see GtaProps), not merged.</summary>
	public readonly List<(IplInstance Inst, IdeFile.ModelDef Def)> Loose = new();

	void AddInstance( (IplInstance Inst, IdeFile.ModelDef Def) placed )
	{
		var (inst, def) = placed;
		if ( def.Time is null && host.Breakable( def.Model ) is not null )
		{
			Loose.Add( placed );
			return;
		}
		// Objects shown only at some hours go in chunks of their own, which the time cycle switches on and off.
		var hours = def.Time is { } t && t.On != t.Off ? t : (On: 0, Off: 0);
		var key = ((int)MathF.Floor( inst.Position.X / ChunkSize ), (int)MathF.Floor( inst.Position.Y / ChunkSize ), hours.On, hours.Off);
		if ( !_chunks.TryGetValue( key, out var chunk ) ) _chunks[key] = chunk = new Chunk();

		var geometry = Geometry( def );
		if ( geometry is not null )
		{
			// Shown only at night (lit windows, neon): bright in the dark, whatever its own colours say.
			var nightOnly = hours.On != hours.Off && (hours.On >= 17 || hours.On < hours.Off && hours.Off <= 7);

			foreach ( var piece in geometry.Pieces )
			{
				if ( !chunk.Buckets.TryGetValue( piece.Material, out var bucket ) )
					chunk.Buckets[piece.Material] = bucket = new Bucket();

				var start = bucket.Vertices.Count;
				for ( var i = 0; i < piece.VertexCount; i++ )
				{
					var p = inst.Rotation.Rotate( piece.Positions[i] ) + inst.Position;
					var n = GtaConvert.Direction( inst.Rotation.Rotate( piece.Normals[i] ) );
					bucket.Vertices.Add( new GtaVertex
					{
						Position = GtaConvert.Position( p ),
						Normal = n,
						Tangent = ModelGeometry.TangentFor( n ),
						TexCoord = piece.UVs[i],
						Color = piece.Colors[i],
						// At night the game swaps each vertex's baked light for its night one; objects without
						// night colours keep a dimmed day colour.
						Night = nightOnly ? new Color32( 235, 220, 185 )
							: piece.NightColors?[i] ?? new Color32( (byte)(piece.Colors[i].r / 3), (byte)(piece.Colors[i].g / 3), (byte)(piece.Colors[i].b / 3) ),
					} );
				}
				foreach ( var index in piece.Indices ) bucket.Indices.Add( start + index );
			}
		}

		// Timed objects overlap their always-there twins (a lit window over a dark one): one collision is enough.
		if ( hours.On == hours.Off && host.GetCollision( def.Model ) is { } col )
			AddCollision( chunk, col, inst );
	}

	static void AddCollision( Chunk chunk, ColModel col, IplInstance inst )
	{
		Vector3 W( RwVec3 v ) => GtaConvert.Position( inst.Rotation.Rotate( v ) + inst.Position );

		// A collision model whose placement puts it somewhere absurd would poison the whole chunk (see ColModel.Sanitized).
		if ( !float.IsFinite( inst.Position.X + inst.Position.Y + inst.Position.Z ) ) return;

		var start = chunk.CollisionVertices.Count;
		foreach ( var v in col.Vertices ) chunk.CollisionVertices.Add( W( v ) );
		foreach ( var (a, b, c) in col.Faces )
		{
			if ( a >= col.Vertices.Count || b >= col.Vertices.Count || c >= col.Vertices.Count ) continue;
			chunk.CollisionIndices.Add( start + a );
			chunk.CollisionIndices.Add( start + b );
			chunk.CollisionIndices.Add( start + c );
		}

		foreach ( var (min, max) in col.Boxes )
			AddBox( chunk, min, max, W );

		// Spheres become boxes that fit inside them: close enough for walking on and bumping into.
		foreach ( var (center, radius) in col.Spheres )
		{
			var r = radius * 0.7f;
			AddBox( chunk, center - new RwVec3( r, r, r ), center + new RwVec3( r, r, r ), W );
		}
	}

	static readonly int[] BoxFaces =
	[
		0, 2, 1, 1, 2, 3, // -z
		4, 5, 6, 5, 7, 6, // +z
		0, 1, 4, 1, 5, 4, // -y
		2, 6, 3, 3, 6, 7, // +y
		0, 4, 2, 2, 4, 6, // -x
		1, 3, 5, 3, 7, 5, // +x
	];

	static void AddBox( Chunk chunk, RwVec3 min, RwVec3 max, Func<RwVec3, Vector3> toWorld )
	{
		var start = chunk.CollisionVertices.Count;
		for ( var i = 0; i < 8; i++ )
		{
			var corner = new RwVec3( (i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z );
			chunk.CollisionVertices.Add( toWorld( corner ) );
		}
		foreach ( var f in BoxFaces ) chunk.CollisionIndices.Add( start + f );
	}

	GameObject CreateChunk( GameObject root, string name, Chunk chunk )
	{
		var go = new GameObject( root, true, name ) { IsStatic = true };

		if ( chunk.Buckets.Count > 0 )
		{
			var builder = Model.Builder.WithName( $"{resourcePath}/{name}" );
			foreach ( var (material, bucket) in chunk.Buckets )
			{
				if ( bucket.Indices.Count == 0 ) continue;
				var mesh = new Mesh( material );
				mesh.CreateVertexBuffer( bucket.Vertices.Count, bucket.Vertices );
				mesh.CreateIndexBuffer( bucket.Indices.Count, bucket.Indices );
				mesh.Bounds = BBox.FromPoints( bucket.Vertices.Select( v => v.Position ) );
				builder.AddMesh( mesh );
			}

			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = builder.Create();
			keep.Add( renderer.Model );
		}

		if ( chunk.CollisionIndices.Count > 0 )
		{
			var physics = Model.Builder.WithName( $"{resourcePath}/{name}_collision" );
			// GTA winds its triangles the other way round from what the engine treats as the front: unflipped, the
			// ground only stops things coming up from below, and players fall straight through it.
			var indices = chunk.CollisionIndices;
			for ( var i = 0; i + 2 < indices.Count; i += 3 )
				(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);

			physics.AddCollisionMesh( chunk.CollisionVertices, indices );
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = physics.Create();
			keep.Add( collider.Model );
			collider.Static = true;
		}

		return go;
	}

	void CreateWater( GameObject root )
	{
		var polys = host.WaterPolygons();
		if ( polys.Count == 0 ) return;

		// For a single region, keep the water near that region's objects.
		BBox? area = null;
		if ( region is not null && _chunks.Count > 0 )
		{
			var keys = _chunks.Keys;
			area = new BBox(
				new Vector3( keys.Min( k => k.Item1 ) * ChunkSize - 200, keys.Min( k => k.Item2 ) * ChunkSize - 200, -1000 ),
				new Vector3( (keys.Max( k => k.Item1 ) + 1) * ChunkSize + 200, (keys.Max( k => k.Item2 ) + 1) * ChunkSize + 200, 1000 ) );
		}

		var verts = new List<GtaVertex>();
		var indices = new List<int>();
		var volumes = new GameObject( root, true, "water volumes" ) { IsStatic = true };
		foreach ( var poly in polys )
		{
			var cx = poly.Average( p => p.X );
			var cy = poly.Average( p => p.Y );
			if ( area is { } a && !a.Contains( new Vector3( cx, cy, 0 ) ) ) continue;

			AddWaterVolume( volumes, poly );

			var start = verts.Count;
			foreach ( var p in poly )
			{
				verts.Add( new GtaVertex
				{
					Position = GtaConvert.Position( p ),
					Normal = Vector3.Up,
					Tangent = new Vector4( Vector3.Forward, 1 ),
					TexCoord = new Vector2( p.X / 8f, p.Y / 8f ),
					Color = new Color32( 255, 255, 255, 255 ),
				} );
			}

			// Corners come in a strip order: 0 1 2 (3), forming triangles 0-1-2 and 1-3-2.
			AddUp( indices, verts, start, start + 1, start + 2 );
			if ( poly.Length == 4 ) AddUp( indices, verts, start + 1, start + 3, start + 2 );
		}

		if ( indices.Count == 0 ) return;

		var mesh = new Mesh( GtaMaterials.Water( host ) );
		mesh.CreateVertexBuffer( verts.Count, verts );
		mesh.CreateIndexBuffer( indices.Count, indices );
		mesh.Bounds = BBox.FromPoints( verts.Select( v => v.Position ) );

		var go = new GameObject( root, true, "water" ) { IsStatic = true };
		var waterModel = Model.Builder.WithName( $"{resourcePath}/water" );
		waterModel.AddMesh( mesh );
		var water = waterModel.Create();
		keep.Add( water );
		go.AddComponent<ModelRenderer>().Model = water;
	}

	const float WaterDepth = 60; // metres: down to the sea bed nearly everywhere

	/// <summary>
	/// Something to swim in under each water polygon: a trigger tagged as water, which s&amp;box's swim movement and
	/// buoyancy look for. Cars (removable) are left to sink, like the game's.
	/// </summary>
	static void AddWaterVolume( GameObject parent, RwVec3[] poly )
	{
		var bounds = BBox.FromPoints( poly.Select( p => GtaConvert.Position( p ) ) );
		var depth = WaterDepth * GtaConvert.Scale;
		var top = bounds.Maxs.z;

		var go = new GameObject( parent, true, "water" ) { IsStatic = true };
		go.Tags.Add( "water" );
		go.WorldPosition = new Vector3( bounds.Center.x, bounds.Center.y, top - depth / 2 );
		var box = go.AddComponent<BoxCollider>();
		box.IsTrigger = true;
		box.Scale = new Vector3( MathF.Max( bounds.Size.x, 1 ), MathF.Max( bounds.Size.y, 1 ), depth );
		var water = go.AddComponent<WaterVolume>();
		water.IgnoreTags.Add( "removable" );
	}

	/// <summary>Add a triangle facing up, whatever order its corners came in.</summary>
	static void AddUp( List<int> indices, List<GtaVertex> verts, int a, int b, int c )
	{
		var n = Vector3.Cross( verts[b].Position - verts[a].Position, verts[c].Position - verts[a].Position );
		if ( n.z < 0 ) (b, c) = (c, b);
		indices.Add( a ); indices.Add( b ); indices.Add( c );
	}

	/// <summary>Sun, sky, ambient light and fog, all run by the game's time cycle.</summary>
	void CreateLighting( GameObject root )
	{
		var sun = new GameObject( root, true, "sun" );
		sun.WorldRotation = Rotation.From( 55, 35, 0 );
		var light = sun.AddComponent<DirectionalLight>();
		light.Shadows = true;
		light.LightColor = new Color( 1f, 0.93f, 0.8f ) * 2.2f;

		var sky = new GameObject( root, true, "sky" );
		var skybox = sky.AddComponent<SkyBox2D>();
		var ambient = sky.AddComponent<AmbientLight>();
		ambient.Color = new Color( 0.35f, 0.38f, 0.45f );

		var fog = sky.AddComponent<Fog>();
		fog.FogEnabled = true;
		fog.DistanceEnabled = true;
		fog.Mode = Sandbox.Rendering.FogMode.Distance;
		fog.HeightEnabled = false;
		fog.ColorSource = FogColorSource.Constant;
		fog.MaximumOpacity = 0.85f;

		new GameObject( root, true, "hud" ).AddComponent<GtaHud>();
		var menu = new GameObject( root, true, "menu" );
		menu.AddComponent<ScreenPanel>().ZIndex = 500;
		menu.AddComponent<GtaMenu>();
		menu.AddComponent<GtaShop>();
		new GameObject( root, true, "players" ).AddComponent<GtaPlayers>();
		new GameObject( root, true, "population" ).AddComponent<GtaPopulation>();
		new GameObject( root, true, "gangs" ).AddComponent<GtaGangs>();
		new GameObject( root, true, "pickups" ).AddComponent<GtaPickups>();
		new GameObject( root, true, "police" ).AddComponent<GtaWanted>();
		new GameObject( root, true, "interiors" ).AddComponent<GtaInteriors>();
		new GameObject( root, true, "props" ).AddComponent<GtaProps>().Region = region;
		new GameObject( root, true, "trains" ).AddComponent<GtaTrains>();
		new GameObject( root, true, "ambience" ).AddComponent<GtaAmbience>();

		var clock = new GameObject( root, true, "time" ) { NetworkMode = NetworkMode.Object };
		var cycle = clock.AddComponent<GtaTimeCycle>();
		cycle.Sun = light;
		cycle.Ambient = ambient;
		cycle.Sky = skybox;
		cycle.Fog = fog;
		cycle.Weather = 0;
		cycle.PreviousWeather = 0;
		cycle.Hour = 12;
	}
}
