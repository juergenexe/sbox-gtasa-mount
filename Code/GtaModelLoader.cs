using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// Builds an s&amp;box model from one .dff: every visible atomic with its materials, bones and skin weights
/// for peds, and a collision shape so it can be spawned as a prop.
/// </summary>
internal sealed class GtaModelLoader( ContentRef source, string txd, IdeFile.ModelDef def ) : ResourceLoader<GtaSaMount>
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

		var geometry = ModelGeometry.Build( Host, dff, txd, def );
		if ( geometry.Pieces.Count == 0 ) return null;

		var builder = Model.Builder.WithName( Path );
		var allPoints = new List<Vector3>();
		var allIndices = new List<int>();
		var rig = geometry.Rig;

		foreach ( var piece in geometry.Pieces )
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
						BlendIndices = piece.BlendIndices[i],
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

		if ( rig is not null )
		{
			// Runtime skinning takes model-space bind transforms.
			foreach ( var bone in rig.Bones )
			{
				var t = GtaConvert.Transform( bone.WorldPosition, bone.WorldRotation );
				builder.AddBone( bone.Name, t.Position, t.Rotation, bone.Parent < 0 ? null : rig.Bones[bone.Parent].Name );
			}
		}

		var size = BBox.FromPoints( allPoints ).Size;
		if ( rig is not null )
		{
			// Peds: a simple upright hull keeps them standing; the NPC prefab adds its own capsule anyway.
			builder.AddCollisionHull( allPoints );
		}
		else if ( MathF.Max( size.x, size.y ) <= MaxHullSize && def?.Kind != "cutscene" )
			builder.AddCollisionHull( allPoints );
		else
			builder.AddTraceMesh( allPoints, allIndices );

		return builder.Create();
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
}
