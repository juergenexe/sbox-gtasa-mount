using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// Builds an s&amp;box model from one .dff: every visible atomic with its materials, bones and skin weights
/// for peds, and a collision shape so it can be spawned as a prop.
/// </summary>
internal sealed class GtaModelLoader( ContentRef source, string txd, IdeFile.ModelDef def, VehiclePart part = VehiclePart.All, string frame = null ) : ResourceLoader<GtaSaMount>
{
	/// <summary>Anything wider than this (in inches) gets a static trace mesh instead of a convex hull.</summary>
	const float MaxHullSize = 60 * GtaConvert.Scale;

	protected override object Load()
	{
		DffFile dff;
		try
		{
			dff = DffFile.Parse( Host.Read( source ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] {Path}: {e.Message}" );
			return null;
		}

		var geometry = ModelGeometry.Build( Host, dff, txd, def, part, frame: frame );
		if ( geometry.Pieces.Count == 0 ) return null;

		var builder = Model.Builder.WithName( Path );
		var allPoints = new List<Vector3>();
		var allIndices = new List<int>();
		var rig = geometry.Rig;

		AddMeshes( builder, geometry.Pieces, rig, allPoints, allIndices );
		if ( rig is not null ) AddBones( builder, rig );

		var size = BBox.FromPoints( allPoints ).Size;
		if ( part is VehiclePart.Wheel or VehiclePart.Flash or VehiclePart.Spinner )
		{
			// Wheels and muzzle flashes are drawn only: the car finds the ground with traces.
		}
		else if ( rig is not null )
		{
			// Peds: a ragdoll and hitboxes on the skeleton. The NPC prefab has its own capsule for walking around.
			PedPhysics.Add( builder, rig );
		}
		else if ( MathF.Max( size.x, size.y ) <= MaxHullSize && def?.Kind != "cutscene" )
			AddHulls( builder, allPoints );
		else
			builder.AddCollisionMesh( allPoints, allIndices );

		return builder.Create();
	}

	/// <summary>One mesh per piece, skinned when there's a rig; every point and index is also collected.</summary>
	internal static void AddMeshes( ModelBuilder builder, IEnumerable<ModelGeometry.Piece> pieces, PedRig rig, List<Vector3> allPoints, List<int> allIndices )
	{
		foreach ( var piece in pieces )
		{
			var pointBase = allPoints.Count;
			var positions = piece.Positions.Select( GtaConvert.Position ).ToArray();
			allPoints.AddRange( positions );
			allIndices.AddRange( piece.Indices.Select( i => pointBase + i ) );

			var mesh = new Mesh( piece.Material );
			if ( rig is not null && piece.BlendIndices is not null )
			{
				var verts = new GtaSkinnedVertex[positions.Length];
				for ( var i = 0; i < verts.Length; i++ )
				{
					var normal = GtaConvert.Direction( piece.Normals[i] );
					verts[i] = new GtaSkinnedVertex
					{
						Position = positions[i],
						Normal = normal,
						Tangent = ModelGeometry.TangentFor( normal ),
						TexCoord = piece.UVs[i],
						Color = piece.Colors[i],
						BlendIndices = PedPhysics.RemapSkin( rig, piece.BlendIndices[i] ),
						BlendWeights = piece.BlendWeights[i],
					};
				}
				mesh.CreateVertexBuffer( verts.Length, verts );
			}
			else
			{
				var verts = new GtaVertex[positions.Length];
				for ( var i = 0; i < verts.Length; i++ )
				{
					var normal = GtaConvert.Direction( piece.Normals[i] );
					verts[i] = new GtaVertex
					{
						Position = positions[i],
						Normal = normal,
						Tangent = ModelGeometry.TangentFor( normal ),
						TexCoord = piece.UVs[i],
						Color = piece.Colors[i],
					};
				}
				mesh.CreateVertexBuffer( verts.Length, verts );
			}

			mesh.CreateIndexBuffer( piece.Indices.Count, piece.Indices );
			mesh.Bounds = BBox.FromPoints( positions );
			builder.AddMesh( mesh );
		}

	}

	/// <summary>Runtime skinning takes model-space bind transforms.</summary>
	internal static void AddBones( ModelBuilder builder, PedRig rig )
	{
		foreach ( var bone in rig.Bones )
		{
			var t = GtaConvert.Transform( bone.WorldPosition, bone.WorldRotation );
			builder.AddBone( bone.Name, t.Position, t.Rotation, bone.Parent < 0 ? null : rig.Bones[bone.Parent].Name );
		}
	}

	/// <summary>
	/// The engine's hull builder fails on hulls with more than about 32 corners, so each hull is made from the
	/// outermost point in each of 30 directions, and long models are cut into a few overlapping slices along
	/// their length, one hull each, to keep the shape.
	/// </summary>
	internal static void AddHulls( ModelBuilder builder, List<Vector3> points )
	{
		if ( points.Count == 0 ) return;

		var bounds = BBox.FromPoints( points );
		var size = bounds.Size;
		var axis = size.x >= size.y ? 0 : 1;
		var length = axis == 0 ? size.x : size.y;
		var slices = Math.Clamp( (int)MathF.Ceiling( length / MathF.Max( MathF.Min( size.z, axis == 0 ? size.y : size.x ) * 1.5f, 1 ) ), 1, 4 );
		var start = axis == 0 ? bounds.Mins.x : bounds.Mins.y;
		var step = length / slices;
		var overlap = step * 0.15f;

		for ( var i = 0; i < slices; i++ )
		{
			var lo = start + step * i - overlap;
			var hi = start + step * (i + 1) + overlap;
			var slice = points.Where( p => (axis == 0 ? p.x : p.y) is var v && v >= lo && v <= hi ).ToList();
			if ( slice.Count < 4 ) continue;
			builder.AddCollisionHull( HullPoints( slice ) );
		}
	}

	internal static List<Vector3> HullPoints( List<Vector3> points, int directions = 30 )
	{
		if ( points.Count <= directions ) return points;

		var chosen = new HashSet<int>();
		var golden = MathF.PI * (3 - MathF.Sqrt( 5 ));
		for ( var i = 0; i < directions; i++ )
		{
			var z = 1 - 2 * (i + 0.5f) / directions;
			var r = MathF.Sqrt( 1 - z * z );
			var dir = new Vector3( MathF.Cos( golden * i ) * r, MathF.Sin( golden * i ) * r, z );

			var best = 0;
			var bestDot = float.MinValue;
			for ( var j = 0; j < points.Count; j++ )
			{
				var d = Vector3.Dot( points[j], dir );
				if ( d > bestDot ) { bestDot = d; best = j; }
			}
			chosen.Add( best );
		}

		return chosen.Select( i => points[i] ).ToList();
	}
}

/// <summary>Vertex layout for static GTA meshes: prelit colour rides along in the colour channel.</summary>
internal struct GtaVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.Color] public Color32 Color;
	/// <summary>The baked light at night (map objects); black for none. The shader fades to it after dark.</summary>
	[VertexLayout.TexCoord( 5 )] public Color32 Night;
}

/// <summary>Vertex layout for skinned peds.</summary>
internal struct GtaSkinnedVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord( 0 )] public Vector2 TexCoord;
	[VertexLayout.Color] public Color32 Color;
	[VertexLayout.BlendIndices] public Color32 BlendIndices;
	[VertexLayout.BlendWeight] public Color32 BlendWeights;
	/// <summary>Unused on peds and cars (black), but the shader reads it for every mesh.</summary>
	[VertexLayout.TexCoord( 5 )] public Color32 Night;
}
