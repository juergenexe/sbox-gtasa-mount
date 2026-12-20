using System.Text;

namespace GtaSa.Formats;

/// <summary>
/// RenderWare binary stream chunk IDs used by San Andreas PC files.
/// </summary>
public static class RwId
{
	public const uint Struct = 0x01;
	public const uint String = 0x02;
	public const uint Extension = 0x03;
	public const uint Texture = 0x06;
	public const uint Material = 0x07;
	public const uint MaterialList = 0x08;
	public const uint FrameList = 0x0E;
	public const uint Geometry = 0x0F;
	public const uint Clump = 0x10;
	public const uint Atomic = 0x14;
	public const uint TextureNative = 0x15;
	public const uint TextureDictionary = 0x16;
	public const uint GeometryList = 0x1A;
	public const uint HAnimPlg = 0x11E;
	public const uint SkinPlg = 0x116;
	public const uint BinMeshPlg = 0x50E;
	public const uint NodeName = 0x0253F2FE;
	public const uint NightColours = 0x0253F2F9; // Rockstar's extra vertex colours: the map's prelight at night
}

/// <summary>
/// A chunk header: uint32 type, uint32 size, uint32 library id stamp. Offsets are into the file buffer.
/// </summary>
public readonly record struct RwChunk( uint Type, int Start, int Size, uint Library )
{
	public const int HeaderSize = 12;

	public int End => Start + Size;

	/// <summary>RenderWare version as 0x3xyzz (e.g. 0x36003 for San Andreas).</summary>
	public uint Version => (Library & 0xFFFF0000) != 0
		? ((Library >> 14) & 0x3FF00) + 0x30000 | ((Library >> 16) & 0x3F)
		: Library << 8;

	public static RwChunk Read( byte[] data, int offset )
	{
		if ( offset + HeaderSize > data.Length )
			throw new InvalidDataException( $"Truncated RenderWare chunk header at {offset}" );

		var type = BitConverter.ToUInt32( data, offset );
		var size = BitConverter.ToUInt32( data, offset + 4 );
		var lib = BitConverter.ToUInt32( data, offset + 8 );
		var start = offset + HeaderSize;

		// Clamp instead of throwing: plenty of modded files have slightly wrong sizes.
		var clamped = (int)Math.Min( size, (uint)(data.Length - start) );
		return new RwChunk( type, start, clamped, lib );
	}

	/// <summary>Direct children of this chunk.</summary>
	public IEnumerable<RwChunk> Children( byte[] data )
	{
		var pos = Start;
		while ( pos + HeaderSize <= End )
		{
			var child = Read( data, pos );
			yield return child;
			pos = child.End;
		}
	}

	public RwChunk? FirstChild( byte[] data, uint type )
	{
		foreach ( var c in Children( data ) )
			if ( c.Type == type ) return c;
		return null;
	}

	public string ReadString( byte[] data )
	{
		var span = data.AsSpan( Start, Size );
		var len = span.IndexOf( (byte)0 );
		if ( len < 0 ) len = span.Length;
		return Encoding.ASCII.GetString( span[..len] ).Trim();
	}
}

/// <summary>
/// Little-endian cursor over a byte array, bounded to one chunk.
/// </summary>
public ref struct RwReader
{
	readonly ReadOnlySpan<byte> _data;
	public int Position;

	public RwReader( byte[] data, RwChunk chunk )
	{
		_data = data.AsSpan( chunk.Start, chunk.Size );
		Position = 0;
	}

	public readonly int Remaining => _data.Length - Position;

	ReadOnlySpan<byte> Take( int count )
	{
		if ( Position + count > _data.Length )
			throw new InvalidDataException( "Read past the end of a RenderWare chunk" );
		var s = _data.Slice( Position, count );
		Position += count;
		return s;
	}

	public byte U8() => Take( 1 )[0];
	public ushort U16() => BitConverter.ToUInt16( Take( 2 ) );
	public uint U32() => BitConverter.ToUInt32( Take( 4 ) );
	public int I32() => BitConverter.ToInt32( Take( 4 ) );
	public float F32() => BitConverter.ToSingle( Take( 4 ) );
	public RwVec3 Vec3() => new( F32(), F32(), F32() );
	public ReadOnlySpan<byte> Bytes( int count ) => Take( count );
	public void Skip( int count ) => Take( count );

	public string FixedString( int length )
	{
		var s = Take( length );
		var len = s.IndexOf( (byte)0 );
		if ( len < 0 ) len = s.Length;
		return Encoding.ASCII.GetString( s[..len] ).Trim();
	}
}

/// <summary>
/// A vector in GTA's own space (metres, X right, Y forward, Z up).
/// Kept separate from s&amp;box's Vector3 so the coordinate conversion happens in one place.
/// </summary>
public readonly record struct RwVec3( float X, float Y, float Z )
{
	public static RwVec3 operator +( RwVec3 a, RwVec3 b ) => new( a.X + b.X, a.Y + b.Y, a.Z + b.Z );
	public static RwVec3 operator -( RwVec3 a, RwVec3 b ) => new( a.X - b.X, a.Y - b.Y, a.Z - b.Z );
	public static RwVec3 operator *( RwVec3 a, float s ) => new( a.X * s, a.Y * s, a.Z * s );

	public static float Dot( RwVec3 a, RwVec3 b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
	public static RwVec3 Cross( RwVec3 a, RwVec3 b ) => new( a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X );

	public float Length => MathF.Sqrt( X * X + Y * Y + Z * Z );

	public RwVec3 Normalized()
	{
		var l = Length;
		return l > 1e-8f ? this * (1f / l) : new RwVec3( 0, 0, 1 );
	}
}

/// <summary>
/// RenderWare frame matrix: three basis rows (right, up, at) plus position.
/// A point p maps to p.X * Right + p.Y * Up + p.Z * At + Pos.
/// </summary>
public readonly record struct RwMatrix( RwVec3 Right, RwVec3 Up, RwVec3 At, RwVec3 Pos )
{
	public static readonly RwMatrix Identity = new( new( 1, 0, 0 ), new( 0, 1, 0 ), new( 0, 0, 1 ), new( 0, 0, 0 ) );

	/// <summary>180 degrees around Z, used to turn a right-side wheel into a left-side one.</summary>
	public static readonly RwMatrix FlipZ = new( new( -1, 0, 0 ), new( 0, -1, 0 ), new( 0, 0, 1 ), new( 0, 0, 0 ) );

	public RwVec3 TransformDir( RwVec3 v ) => Right * v.X + Up * v.Y + At * v.Z;
	public RwVec3 TransformPoint( RwVec3 v ) => TransformDir( v ) + Pos;

	/// <summary>Apply <paramref name="local"/> first, then this.</summary>
	public RwMatrix Then( RwMatrix local ) => new(
		TransformDir( local.Right ),
		TransformDir( local.Up ),
		TransformDir( local.At ),
		TransformPoint( local.Pos ) );
}
