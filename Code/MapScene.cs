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

	protected override void BuildScene()
	{
		var map = Maps.First( m => m.Region == region );
		new MapBuilder( Host, Path, region ).Build( map.Spawn );
	}
}

internal sealed class MapBuilder( GtaSaMount host, string resourcePath, string region )
{
	const float ChunkSize = 500f; // metres
	const int NoonHour = 12;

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
	readonly Dictionary<(int, int), Chunk> _chunks = new();

	public void Build( RwVec3 spawn )
	{
		var instances = host.Placements( region );
		Log.Info( $"[gtasa] Building {region ?? "all of San Andreas"}: {instances.Count} objects" );

		foreach ( var inst in instances )
			AddInstance( inst );

		var root = new GameObject( true, "san_andreas" ) { IsStatic = true };
		var built = 0;
		foreach ( var ((cx, cy), chunk) in _chunks )
		{
			CreateChunk( root, $"chunk_{cx}_{cy}", chunk );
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

	void AddInstance( (IplInstance Inst, IdeFile.ModelDef Def) placed )
	{
		var (inst, def) = placed;
		if ( !def.VisibleAt( NoonHour ) ) return;

		var key = ((int)MathF.Floor( inst.Position.X / ChunkSize ), (int)MathF.Floor( inst.Position.Y / ChunkSize ));
		if ( !_chunks.TryGetValue( key, out var chunk ) ) _chunks[key] = chunk = new Chunk();

		var geometry = Geometry( def );
		if ( geometry is not null )
		{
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
					} );
				}
				foreach ( var index in piece.Indices ) bucket.Indices.Add( start + index );
			}
		}

		if ( host.GetCollision( def.Model ) is { } col )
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

	void CreateChunk( GameObject root, string name, Chunk chunk )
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
			collider.Static = true;
		}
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
		foreach ( var poly in polys )
		{
			var cx = poly.Average( p => p.X );
			var cy = poly.Average( p => p.Y );
			if ( area is { } a && !a.Contains( new Vector3( cx, cy, 0 ) ) ) continue;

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
		go.AddComponent<ModelRenderer>().Model = waterModel.Create();
	}

	/// <summary>Add a triangle facing up, whatever order its corners came in.</summary>
	static void AddUp( List<int> indices, List<GtaVertex> verts, int a, int b, int c )
	{
		var n = Vector3.Cross( verts[b].Position - verts[a].Position, verts[c].Position - verts[a].Position );
		if ( n.z < 0 ) (b, c) = (c, b);
		indices.Add( a ); indices.Add( b ); indices.Add( c );
	}

	static void CreateLighting( GameObject root )
	{
		var sun = new GameObject( root, true, "sun" );
		sun.WorldRotation = Rotation.From( 55, 35, 0 );
		var light = sun.AddComponent<DirectionalLight>();
		light.Shadows = true;
		light.LightColor = new Color( 1f, 0.93f, 0.8f ) * 2.2f;

		var sky = new GameObject( root, true, "sky" );
		sky.AddComponent<SkyBox2D>();
		sky.AddComponent<AmbientLight>().Color = new Color( 0.35f, 0.38f, 0.45f );
	}
}
