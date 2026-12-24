using System.Globalization;
using System.Text;

namespace GtaSa.Formats;

/// <summary>One placed object from an item placement file.</summary>
public readonly record struct IplInstance( int Id, string Model, int Interior, RwVec3 Position, RwQuat Rotation, int Lod );

/// <summary>
/// Item placement (.ipl). Text files in data/maps, plus binary "bnry" stream files inside gta3.img
/// (e.g. lae_stream0.ipl) that belong to the text file of the same area.
///
/// Text "inst" line:  id, model, interior, x, y, z, rx, ry, rz, rw, lod
/// Binary: char[4] "bnry", int32 instCount, 3 unused counts, int32 carCount, 1 unused count,
///         int32 instOffset, ... ; instance = float x, y, z, rx, ry, rz, rw, int32 id, interior, lod (40 bytes)
///
/// Placement rotations are stored inverted, so they are conjugated here.
/// </summary>
public static class IplFile
{
	public static List<IplInstance> ParseText( string text )
	{
		var result = new List<IplInstance>();
		string section = null;

		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw;
			var hash = line.IndexOf( '#' );
			if ( hash >= 0 ) line = line[..hash];
			line = line.Trim();
			if ( line.Length == 0 ) continue;

			if ( section is null ) { section = line.ToLowerInvariant(); continue; }
			if ( line.Equals( "end", StringComparison.OrdinalIgnoreCase ) ) { section = null; continue; }
			if ( section != "inst" ) continue;

			var p = line.Split( ',', StringSplitOptions.TrimEntries );
			if ( p.Length < 10 ) continue;

			try
			{
				var i = 0;
				var id = int.Parse( p[i++], CultureInfo.InvariantCulture );
				var model = p[i++];
				var interior = p.Length >= 11 ? int.Parse( p[i++], CultureInfo.InvariantCulture ) : 0;
				var pos = new RwVec3( F( p[i++] ), F( p[i++] ), F( p[i++] ) );
				var rot = new RwQuat( F( p[i++] ), F( p[i++] ), F( p[i++] ), F( p[i++] ) ).Conjugate.Normalized();
				var lod = i < p.Length ? int.Parse( p[i], CultureInfo.InvariantCulture ) : -1;
				result.Add( new IplInstance( id, model, interior, pos, rot, lod ) );
			}
			catch ( FormatException ) { }
		}

		return result;
	}

	public static List<IplInstance> ParseBinary( byte[] data )
	{
		var result = new List<IplInstance>();
		if ( data.Length < 76 || Encoding.ASCII.GetString( data, 0, 4 ) != "bnry" ) return result;

		var count = BitConverter.ToInt32( data, 4 );
		var offset = BitConverter.ToInt32( data, 28 );
		if ( count < 0 || offset < 0 ) return result;

		for ( var n = 0; n < count && offset + (n + 1) * 40 <= data.Length; n++ )
		{
			var o = offset + n * 40;
			float R( int k ) => BitConverter.ToSingle( data, o + k * 4 );
			var pos = new RwVec3( R( 0 ), R( 1 ), R( 2 ) );
			var rot = new RwQuat( R( 3 ), R( 4 ), R( 5 ), R( 6 ) ).Conjugate.Normalized();
			var id = BitConverter.ToInt32( data, o + 28 );
			var interior = BitConverter.ToInt32( data, o + 32 );
			var lod = BitConverter.ToInt32( data, o + 36 );
			result.Add( new IplInstance( id, null, interior, pos, rot, lod ) );
		}

		return result;
	}

	static float F( string s ) => float.Parse( s, CultureInfo.InvariantCulture );
}

/// <summary>
/// Collision files (.col). One file holds many models, each entry:
///   char[4] "COLL" / "COL2" / "COL3" / "COL4", uint32 size (of the rest), char[22] model name, uint16 model id
/// Version 1 (COLL): bounds, then counted lists of spheres, lines, boxes, float vertices, faces.
/// Version 2+: bounds, uint16 spheres, uint16 boxes, uint32 faces, uint8 lines, pad, uint32 flags,
///   offsets (relative to the byte after the fourcc) of spheres, boxes, lines, vertices, faces, planes.
///   Vertices are int16 / 128; faces are uint16 a, b, c, uint8 material, uint8 light.
/// </summary>
public sealed class ColModel
{
	public string Name;
	public List<RwVec3> Vertices = new();
	public List<(int A, int B, int C)> Faces = new();
	public List<(RwVec3 Min, RwVec3 Max)> Boxes = new();
	public List<(RwVec3 Center, float Radius)> Spheres = new();

	public bool IsEmpty => Faces.Count == 0 && Boxes.Count == 0 && Spheres.Count == 0;

	/// <summary>Every model in a .col file, keyed by name.</summary>
	public static IEnumerable<ColModel> ReadAll( byte[] data )
	{
		var pos = 0;
		while ( pos + 32 <= data.Length )
		{
			var fourcc = Encoding.ASCII.GetString( data, pos, 4 );
			if ( !fourcc.StartsWith( "COL" ) ) yield break;

			var size = BitConverter.ToInt32( data, pos + 4 );
			var end = pos + 8 + size;
			if ( size <= 0 || end > data.Length ) yield break;

			ColModel model = null;
			try
			{
				model = (fourcc == "COLL" ? ReadV1( data, pos, end ) : ReadV2( data, pos, end ))?.Sanitized();
			}
			catch ( Exception e ) when ( e is ArgumentException or IndexOutOfRangeException or InvalidDataException ) { }

			if ( model is not null ) yield return model;
			pos = end;
		}
	}

	static string Name22( byte[] data, int at )
	{
		var span = data.AsSpan( at, 22 );
		var end = span.IndexOf( (byte)0 );
		return Encoding.ASCII.GetString( span[..(end < 0 ? 22 : end)] ).Trim();
	}

	static RwVec3 V( byte[] d, int o ) => new( BitConverter.ToSingle( d, o ), BitConverter.ToSingle( d, o + 4 ), BitConverter.ToSingle( d, o + 8 ) );

	/// <summary>No GTA model is anywhere near this big: anything past it is a misread, not geometry.</summary>
	const float MaxExtent = 5000f;

	static bool Sane( float f ) => float.IsFinite( f ) && MathF.Abs( f ) < MaxExtent;
	static bool Sane( RwVec3 v ) => Sane( v.X ) && Sane( v.Y ) && Sane( v.Z );
	static bool SaneBox( RwVec3 min, RwVec3 max ) => Sane( min ) && Sane( max ) && min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z;

	/// <summary>
	/// Drops spheres and boxes with nonsense numbers. One NaN or infinite vertex makes the engine throw away a whole
	/// collision mesh, and each map chunk merges hundreds of models into one, so a single bad shape would leave
	/// a whole 500 m stretch of the map without collision.
	/// </summary>
	ColModel Sanitized()
	{
		Spheres.RemoveAll( s => !Sane( s.Center ) || !Sane( s.Radius ) || s.Radius <= 0 );
		Boxes.RemoveAll( b => !SaneBox( b.Min, b.Max ) );
		if ( Vertices.Any( v => !Sane( v ) ) ) { Vertices.Clear(); Faces.Clear(); }
		return this;
	}

	static ColModel ReadV1( byte[] d, int start, int end )
	{
		var m = new ColModel { Name = Name22( d, start + 8 ) };
		var p = start + 32 + 40; // header + bounds (radius, center, min, max)

		int Count() { var c = BitConverter.ToInt32( d, p ); p += 4; if ( c < 0 || c > 100000 ) throw new InvalidDataException(); return c; }

		var spheres = Count();
		for ( var i = 0; i < spheres; i++, p += 20 ) m.Spheres.Add( (V( d, p + 4 ), BitConverter.ToSingle( d, p )) );

		var lines = Count();
		p += lines * 24;

		var boxes = Count();
		for ( var i = 0; i < boxes; i++, p += 28 ) m.Boxes.Add( (V( d, p ), V( d, p + 12 )) );

		var verts = Count();
		for ( var i = 0; i < verts; i++, p += 12 ) m.Vertices.Add( V( d, p ) );

		var faces = Count();
		for ( var i = 0; i < faces && p + 16 <= end; i++, p += 16 )
			m.Faces.Add( (BitConverter.ToInt32( d, p ), BitConverter.ToInt32( d, p + 4 ), BitConverter.ToInt32( d, p + 8 )) );

		return m;
	}

	static ColModel ReadV2( byte[] d, int start, int end )
	{
		var m = new ColModel { Name = Name22( d, start + 8 ) };
		var h = start + 32 + 40; // header + bounds (min, max, center, radius)
		var baseOffset = start + 4;

		// u16 spheres, u16 boxes, u16 faces, u8 lines, u8 padding, u32 flags, then the offsets of the spheres, boxes,
		// lines (or cones), vertices, faces and face planes. Offsets count from just after the fourcc.
		var numSpheres = BitConverter.ToUInt16( d, h );
		var numBoxes = BitConverter.ToUInt16( d, h + 2 );
		var numFaces = (int)BitConverter.ToUInt16( d, h + 4 );
		var offSpheres = BitConverter.ToInt32( d, h + 12 );
		var offBoxes = BitConverter.ToInt32( d, h + 16 );
		var offVerts = BitConverter.ToInt32( d, h + 24 );
		var offFaces = BitConverter.ToInt32( d, h + 28 );

		// An offset that points back into this header means there's nothing there.
		var firstData = h + 36 - baseOffset;
		if ( offSpheres < firstData ) numSpheres = 0;
		if ( offBoxes < firstData ) numBoxes = 0;
		if ( offVerts < firstData || offFaces < firstData ) numFaces = 0;

		for ( var i = 0; i < numSpheres; i++ )
		{
			var o = baseOffset + offSpheres + i * 20;
			if ( o + 20 > end ) break;
			m.Spheres.Add( (V( d, o ), BitConverter.ToSingle( d, o + 12 )) );
		}

		for ( var i = 0; i < numBoxes; i++ )
		{
			var o = baseOffset + offBoxes + i * 28;
			if ( o + 28 > end ) break;
			m.Boxes.Add( (V( d, o ), V( d, o + 12 )) );
		}

		if ( numFaces > 0 && offFaces > 0 && offVerts > 0 )
		{
			var maxIndex = -1;
			for ( var i = 0; i < numFaces; i++ )
			{
				var o = baseOffset + offFaces + i * 8;
				if ( o + 8 > end ) break;
				int a = BitConverter.ToUInt16( d, o ), b = BitConverter.ToUInt16( d, o + 2 ), c = BitConverter.ToUInt16( d, o + 4 );
				m.Faces.Add( (a, b, c) );
				maxIndex = Math.Max( maxIndex, Math.Max( a, Math.Max( b, c ) ) );
			}

			for ( var i = 0; i <= maxIndex; i++ )
			{
				var o = baseOffset + offVerts + i * 6;
				if ( o + 6 > end ) { m.Faces.Clear(); break; }
				m.Vertices.Add( new RwVec3( BitConverter.ToInt16( d, o ) / 128f, BitConverter.ToInt16( d, o + 2 ) / 128f, BitConverter.ToInt16( d, o + 4 ) / 128f ) );
			}
		}

		return m;
	}
}

/// <summary>
/// data/water.dat: water polygons. After a "processed" line, each line holds 3 or 4 corners of
/// 7 numbers (x, y, z, flow x, flow y, unknown, wave height) followed by a flag.
/// </summary>
public static class WaterFile
{
	public static List<RwVec3[]> Parse( string text )
	{
		var result = new List<RwVec3[]>();
		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || char.IsLetter( line[0] ) || line[0] == '#' ) continue;

			var nums = line.Split( (char[])[' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries )
				.Select( s => float.TryParse( s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : float.NaN )
				.ToArray();

			var corners = nums.Length >= 29 ? 4 : nums.Length >= 22 ? 3 : 0;
			if ( corners == 0 ) continue;

			var poly = new RwVec3[corners];
			for ( var c = 0; c < corners; c++ )
				poly[c] = new RwVec3( nums[c * 7], nums[c * 7 + 1], nums[c * 7 + 2] );
			if ( poly.Any( p => float.IsNaN( p.X ) || float.IsNaN( p.Y ) || float.IsNaN( p.Z ) ) ) continue;

			result.Add( poly );
		}
		return result;
	}
}

/// <summary>
/// The "enex" sections of the .ipl files: the game's doors between the streets and its interiors. Each marker is a
/// box you walk into, and where you're put when you come out of it. Markers with the same name are the two (or
/// more) ends of one door: a shop's interior has one marker, each of its branches in the street another.
/// Line: x, y, z, angle, width, depth, 8, out x, out y, out z, out angle, interior, flags, "name", sky, peds, open, close
/// </summary>
public static class EnexFile
{
	public readonly record struct Marker( string Name, RwVec3 Position, float Angle, float Width, float Depth, RwVec3 Out, float OutAngle, int Interior, int Flags, int Open, int Close );

	public static List<Marker> Parse( string text )
	{
		var markers = new List<Marker>();
		var inside = false;
		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.Equals( "enex", StringComparison.OrdinalIgnoreCase ) ) { inside = true; continue; }
			if ( line.Equals( "end", StringComparison.OrdinalIgnoreCase ) ) { inside = false; continue; }
			if ( !inside || line.Length == 0 || line.StartsWith( '#' ) ) continue;

			var quote = line.IndexOf( '"' );
			var close = quote < 0 ? -1 : line.IndexOf( '"', quote + 1 );
			if ( close < 0 ) continue;
			var name = line[(quote + 1)..close];
			var before = line[..quote].Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
			var after = line[(close + 1)..].Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
			if ( before.Length < 13 || name.Length == 0 ) continue;

			float F( string v ) => float.TryParse( v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : 0;
			int I( string v ) => (int)F( v );
			markers.Add( new Marker( name,
				new RwVec3( F( before[0] ), F( before[1] ), F( before[2] ) ), F( before[3] ), F( before[4] ), F( before[5] ),
				new RwVec3( F( before[7] ), F( before[8] ), F( before[9] ) ), F( before[10] ), I( before[11] ), I( before[12] ),
				after.Length > 2 ? I( after[2] ) : 0, after.Length > 3 ? I( after[3] ) : 24 ) );
		}
		return markers;
	}
}
