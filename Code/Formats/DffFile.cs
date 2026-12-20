namespace GtaSa.Formats;

/// <summary>
/// RenderWare clump (.dff), PC (non-native) geometry only.
///
/// Clump
///   Struct          atomic count, ...
///   Frame List      Struct (count, 56 bytes per frame) + one Extension per frame (node name)
///   Geometry List   Struct (count) + Geometry*
///   Atomic*         Struct (frame index, geometry index, flags, unused)
///
/// Geometry
///   Struct          flags, triangle count, vertex count, morph target count,
///                   [prelit colours], [uv sets], triangles, morph target 0 (positions, normals)
///   Material List   Struct (count, indices; -1 = new material) + Material*
///   Extension       Bin Mesh PLG (used when the struct has no triangles), skin, night colours, 2dfx...
/// </summary>
public sealed class DffFile
{
	public List<RwFrame> Frames { get; } = new();
	public List<RwGeometry> Geometries { get; } = new();
	public List<RwAtomic> Atomics { get; } = new();

	public static DffFile Parse( byte[] data )
	{
		// Some San Andreas models put a UV animation dictionary before the clump: skip to the clump.
		var pos = 0;
		RwChunk? clump = null;
		while ( pos + RwChunk.HeaderSize <= data.Length )
		{
			var c = RwChunk.Read( data, pos );
			if ( c.Type == RwId.Clump ) { clump = c; break; }
			pos = c.End;
		}

		if ( clump is null ) throw new InvalidDataException( "No clump found in dff" );

		var dff = new DffFile();
		foreach ( var chunk in clump.Value.Children( data ) )
		{
			switch ( chunk.Type )
			{
				case RwId.FrameList: dff.ReadFrames( data, chunk ); break;
				case RwId.GeometryList: dff.ReadGeometries( data, chunk ); break;
				case RwId.Atomic: dff.ReadAtomic( data, chunk ); break;
			}
		}

		return dff;
	}

	void ReadFrames( byte[] data, RwChunk list )
	{
		var extensionIndex = 0;
		foreach ( var chunk in list.Children( data ) )
		{
			if ( chunk.Type == RwId.Struct )
			{
				var r = new RwReader( data, chunk );
				var count = r.I32();
				for ( var i = 0; i < count; i++ )
				{
					var right = r.Vec3();
					var up = r.Vec3();
					var at = r.Vec3();
					var pos = r.Vec3();
					var parent = r.I32();
					r.U32(); // matrix creation flags
					Frames.Add( new RwFrame { Local = new RwMatrix( right, up, at, pos ), Parent = parent, Name = "" } );
				}
			}
			else if ( chunk.Type == RwId.Extension )
			{
				if ( extensionIndex < Frames.Count )
				{
					var frame = Frames[extensionIndex];
					var name = chunk.FirstChild( data, RwId.NodeName );
					if ( name is not null )
						frame.Name = System.Text.Encoding.ASCII.GetString( data, name.Value.Start, name.Value.Size ).TrimEnd( '\0' ).Trim();

					var hanim = chunk.FirstChild( data, RwId.HAnimPlg );
					if ( hanim is not null ) ReadHAnim( data, hanim.Value, frame );
				}
				extensionIndex++;
			}
		}

		// Resolve world matrices. Parents always come before children in a frame list,
		// but guard against broken files anyway.
		for ( var i = 0; i < Frames.Count; i++ )
		{
			var f = Frames[i];
			f.World = f.Parent >= 0 && f.Parent < i ? Frames[f.Parent].World.Then( f.Local ) : f.Local;
		}
	}

	/// <summary>
	/// HAnim PLG: every bone frame carries its bone id, and the hierarchy root also lists
	/// all bones in skinning order (the order Skin PLG bone indices refer to).
	/// </summary>
	static void ReadHAnim( byte[] data, RwChunk chunk, RwFrame frame )
	{
		var r = new RwReader( data, chunk );
		r.U32(); // version 0x100
		frame.BoneId = r.I32();
		var count = r.I32();
		if ( count <= 0 ) return;

		r.U32(); // flags
		r.U32(); // keyframe size
		frame.Hierarchy = new List<int>( count );
		for ( var i = 0; i < count; i++ )
		{
			frame.Hierarchy.Add( r.I32() ); // bone id
			r.I32(); // index
			r.I32(); // flags (push / pop)
		}
	}

	/// <summary>The frame index of each skinning bone, in Skin PLG order. Empty when the model has no skeleton.</summary>
	public List<int> SkinBoneFrames()
	{
		var hierarchy = Frames.FirstOrDefault( f => f.Hierarchy is { Count: > 0 } )?.Hierarchy;
		if ( hierarchy is null ) return new();

		var result = new List<int>( hierarchy.Count );
		foreach ( var id in hierarchy )
		{
			var frame = Frames.FindIndex( f => f.BoneId == id );
			if ( frame < 0 ) return new();
			result.Add( frame );
		}
		return result;
	}

	void ReadGeometries( byte[] data, RwChunk list )
	{
		foreach ( var chunk in list.Children( data ) )
		{
			if ( chunk.Type == RwId.Geometry )
				Geometries.Add( RwGeometry.Parse( data, chunk ) );
		}
	}

	void ReadAtomic( byte[] data, RwChunk chunk )
	{
		var st = chunk.FirstChild( data, RwId.Struct );
		if ( st is null ) return;
		var r = new RwReader( data, st.Value );
		var frame = r.I32();
		var geometry = r.I32();
		var flags = r.U32();
		Atomics.Add( new RwAtomic( frame, geometry, flags ) );
	}
}

public sealed class RwFrame
{
	public RwMatrix Local;
	public RwMatrix World;
	public int Parent;
	public string Name;

	/// <summary>HAnim bone id, or -1 when this frame is not a bone.</summary>
	public int BoneId = -1;

	/// <summary>On the hierarchy root only: every bone id in skinning order.</summary>
	public List<int> Hierarchy;
}

public readonly record struct RwAtomic( int Frame, int Geometry, uint Flags );

public readonly record struct RwTriangle( int A, int B, int C, int Material );

public sealed class RwMaterial
{
	/// <summary>Material colour, RGBA 0-255. Vehicles use special colours here as paint placeholders.</summary>
	public byte R, G, B, A;
	public string Texture;
	public string Mask;
}

public sealed class RwGeometry
{
	const uint FlagTextured = 0x04;
	const uint FlagPrelit = 0x08;
	const uint FlagNormals = 0x10;
	const uint FlagTextured2 = 0x80;
	const uint FlagNative = 0x01000000;

	public RwVec3[] Positions = [];
	public RwVec3[] Normals;
	public float[] UVs;                 // first UV set, interleaved u,v
	public byte[] Colors;               // prelit colours, RGBA per vertex
	public byte[] NightColors;          // the same at night (map objects), or null
	public List<RwTriangle> Triangles = new();
	public List<RwMaterial> Materials = new();

	/// <summary>Skin PLG: four bone indices and four weights per vertex, or null when not skinned.</summary>
	public byte[] SkinIndices;
	public float[] SkinWeights;

	public int VertexCount => Positions.Length;

	public static RwGeometry Parse( byte[] data, RwChunk chunk )
	{
		var g = new RwGeometry();
		RwChunk? binMesh = null;

		foreach ( var child in chunk.Children( data ) )
		{
			switch ( child.Type )
			{
				case RwId.Struct: g.ReadStruct( data, child ); break;
				case RwId.MaterialList: g.ReadMaterials( data, child ); break;
				case RwId.Extension:
					binMesh = child.FirstChild( data, RwId.BinMeshPlg );
					var skin = child.FirstChild( data, RwId.SkinPlg );
					if ( skin is not null ) g.ReadSkin( data, skin.Value );
					if ( child.FirstChild( data, RwId.NightColours ) is { } night ) g.ReadNightColours( data, night );
					break;
			}
		}

		if ( g.Triangles.Count == 0 && binMesh is not null )
			g.ReadBinMesh( data, binMesh.Value );

		return g;
	}

	/// <summary>Night colours: uint32 present (non-zero), then RGBA per vertex.</summary>
	void ReadNightColours( byte[] data, RwChunk chunk )
	{
		var r = new RwReader( data, chunk );
		if ( r.U32() == 0 || chunk.Size < 4 + VertexCount * 4 || VertexCount == 0 ) return;
		NightColors = r.Bytes( VertexCount * 4 ).ToArray();
	}

	void ReadStruct( byte[] data, RwChunk chunk )
	{
		var r = new RwReader( data, chunk );
		var flags = r.U32();
		var triCount = r.I32();
		var vertCount = r.I32();
		var morphCount = r.I32();

		if ( chunk.Version < 0x34000 )
			r.Skip( 12 ); // ambient, specular, diffuse (old files only)

		if ( (flags & FlagNative) != 0 )
			throw new InvalidDataException( "Console (native) geometry is not supported, use the PC version of the game" );

		if ( vertCount < 0 || vertCount > 1_000_000 || triCount < 0 || triCount > 2_000_000 )
			throw new InvalidDataException( $"Implausible geometry size ({vertCount} verts, {triCount} tris)" );

		if ( (flags & FlagPrelit) != 0 )
			Colors = r.Bytes( vertCount * 4 ).ToArray();

		var uvSets = (int)((flags >> 16) & 0xFF);
		if ( uvSets == 0 )
			uvSets = (flags & FlagTextured2) != 0 ? 2 : (flags & FlagTextured) != 0 ? 1 : 0;

		for ( var set = 0; set < uvSets; set++ )
		{
			if ( set == 0 )
			{
				UVs = new float[vertCount * 2];
				for ( var i = 0; i < UVs.Length; i++ ) UVs[i] = r.F32();
			}
			else
			{
				r.Skip( vertCount * 8 ); // second UV set (reflection / lightmaps), unused here
			}
		}

		for ( var i = 0; i < triCount; i++ )
		{
			// Stored as v2, v1, material, v3.
			int v2 = r.U16(), v1 = r.U16(), mat = r.U16(), v3 = r.U16();
			Triangles.Add( new RwTriangle( v1, v2, v3, mat ) );
		}

		if ( morphCount < 1 ) return;

		r.Skip( 16 ); // bounding sphere
		var hasVerts = r.U32() != 0;
		var hasNormals = r.U32() != 0;

		Positions = new RwVec3[vertCount];
		if ( hasVerts )
			for ( var i = 0; i < vertCount; i++ ) Positions[i] = r.Vec3();

		if ( hasNormals && (flags & FlagNormals) != 0 )
		{
			Normals = new RwVec3[vertCount];
			for ( var i = 0; i < vertCount; i++ ) Normals[i] = r.Vec3();
		}
		else if ( hasNormals )
		{
			r.Skip( vertCount * 12 );
		}
	}

	/// <summary>
	/// Skin PLG: uint8 bone count, used bone count, max weights, pad; used bones[];
	/// uint8 indices[vertexCount * 4]; float weights[vertexCount * 4]; inverse bind matrices (ignored,
	/// the frame hierarchy gives the same bind pose).
	/// </summary>
	void ReadSkin( byte[] data, RwChunk chunk )
	{
		var count = VertexCount;
		if ( count == 0 ) return;

		var r = new RwReader( data, chunk );
		r.U8(); // bone count
		var used = r.U8();
		r.U8(); // max weights per vertex
		r.U8();
		r.Skip( used );

		if ( r.Remaining < count * 4 * 5 ) return;
		SkinIndices = r.Bytes( count * 4 ).ToArray();
		SkinWeights = new float[count * 4];
		for ( var i = 0; i < SkinWeights.Length; i++ ) SkinWeights[i] = r.F32();
	}

	void ReadMaterials( byte[] data, RwChunk chunk )
	{
		List<int> indices = new();
		List<RwMaterial> parsed = new();

		foreach ( var child in chunk.Children( data ) )
		{
			if ( child.Type == RwId.Struct )
			{
				var r = new RwReader( data, child );
				var count = r.I32();
				for ( var i = 0; i < count; i++ ) indices.Add( r.I32() );
			}
			else if ( child.Type == RwId.Material )
			{
				parsed.Add( ReadMaterial( data, child ) );
			}
		}

		var next = 0;
		foreach ( var index in indices )
		{
			if ( index < 0 )
				Materials.Add( next < parsed.Count ? parsed[next++] : new RwMaterial { R = 255, G = 255, B = 255, A = 255 } );
			else
				Materials.Add( index < Materials.Count ? Materials[index] : new RwMaterial { R = 255, G = 255, B = 255, A = 255 } );
		}
	}

	static RwMaterial ReadMaterial( byte[] data, RwChunk chunk )
	{
		var m = new RwMaterial { R = 255, G = 255, B = 255, A = 255 };

		foreach ( var child in chunk.Children( data ) )
		{
			if ( child.Type == RwId.Struct )
			{
				var r = new RwReader( data, child );
				r.U32(); // flags
				m.R = r.U8(); m.G = r.U8(); m.B = r.U8(); m.A = r.U8();
			}
			else if ( child.Type == RwId.Texture )
			{
				var strings = child.Children( data ).Where( c => c.Type == RwId.String ).ToList();
				if ( strings.Count > 0 ) m.Texture = strings[0].ReadString( data );
				if ( strings.Count > 1 ) m.Mask = strings[1].ReadString( data );
			}
		}

		return m;
	}

	void ReadBinMesh( byte[] data, RwChunk chunk )
	{
		var r = new RwReader( data, chunk );
		var strip = r.U32() == 1;
		var meshCount = r.U32();
		r.U32(); // total index count

		for ( var m = 0; m < meshCount; m++ )
		{
			var count = (int)r.U32();
			var material = (int)r.U32();
			var idx = new int[count];
			for ( var i = 0; i < count; i++ ) idx[i] = (int)r.U32();

			if ( !strip )
			{
				for ( var i = 0; i + 2 < count; i += 3 )
					Triangles.Add( new RwTriangle( idx[i], idx[i + 1], idx[i + 2], material ) );
				continue;
			}

			for ( var i = 0; i + 2 < count; i++ )
			{
				int a = idx[i], b = idx[i + 1], c = idx[i + 2];
				if ( a == b || b == c || a == c ) continue; // degenerate joins between strips
				Triangles.Add( (i & 1) == 0 ? new RwTriangle( a, b, c, material ) : new RwTriangle( b, a, c, material ) );
			}
		}
	}
}
