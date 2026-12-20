namespace GtaSa.Formats;

/// <summary>
/// San Andreas' text, text/american.gxt: a TABL of named tables, each a TKEY list of (offset, key hash) and a
/// TDAT block of zero-terminated 8-bit strings. Only the MAIN table is read: zone names, vehicle names and the
/// like. Keys are found by hash, an inverted CRC32 of the upper-cased key.
/// </summary>
public sealed class GxtFile
{
	readonly Dictionary<uint, string> _text = new();

	public static GxtFile Parse( byte[] d )
	{
		var gxt = new GxtFile();
		if ( d.Length < 20 || System.Text.Encoding.ASCII.GetString( d, 4, 4 ) != "TABL" ) return gxt;

		var tablesSize = BitConverter.ToInt32( d, 8 );
		if ( tablesSize < 12 ) return gxt;
		var main = BitConverter.ToInt32( d, 12 + 8 ); // the first table is MAIN, and has no name before its TKEY
		if ( main + 8 > d.Length || System.Text.Encoding.ASCII.GetString( d, main, 4 ) != "TKEY" ) return gxt;

		var keySize = BitConverter.ToInt32( d, main + 4 );
		var dat = main + 8 + keySize;
		if ( dat + 8 > d.Length || System.Text.Encoding.ASCII.GetString( d, dat, 4 ) != "TDAT" ) return gxt;
		var data = dat + 8;

		for ( var i = 0; i + 8 <= keySize; i += 8 )
		{
			var offset = BitConverter.ToInt32( d, main + 8 + i );
			var hash = BitConverter.ToUInt32( d, main + 8 + i + 4 );
			var start = data + offset;
			if ( start < 0 || start >= d.Length ) continue;
			var end = Array.IndexOf( d, (byte)0, start );
			if ( end < 0 ) end = d.Length;
			gxt._text[hash] = Clean( System.Text.Encoding.Latin1.GetString( d, start, end - start ) );
		}

		return gxt;
	}

	/// <summary>The text for a key such as "GAN" (Ganton), or null.</summary>
	public string this[string key] => key is not null && _text.TryGetValue( Hash( key ), out var t ) ? t : null;

	/// <summary>Drop the game's colour and button markers (~r~, ~k~~PED_FIREWEAPON~ and so on).</summary>
	static string Clean( string s )
	{
		if ( !s.Contains( '~' ) ) return s;
		var sb = new System.Text.StringBuilder();
		var inMarker = false;
		foreach ( var c in s )
		{
			if ( c == '~' ) { inMarker = !inMarker; continue; }
			if ( !inMarker ) sb.Append( c );
		}
		return sb.ToString();
	}

	static readonly uint[] Table = MakeTable();

	static uint[] MakeTable()
	{
		var t = new uint[256];
		for ( uint i = 0; i < 256; i++ )
		{
			var c = i;
			for ( var k = 0; k < 8; k++ ) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
			t[i] = c;
		}
		return t;
	}

	public static uint Hash( string key )
	{
		var crc = 0xFFFFFFFFu;
		foreach ( var ch in key.ToUpperInvariant() )
			crc = Table[(crc ^ (byte)ch) & 0xFF] ^ (crc >> 8);
		return crc; // the game leaves out CRC32's final inversion
	}
}

/// <summary>data/info.zon: the named areas of San Andreas (Ganton, Idlewood, ...), as boxes with a text key.</summary>
public static class ZoneFile
{
	public readonly record struct Zone( Vector3 Min, Vector3 Max, string TextKey )
	{
		public float Area => (Max.x - Min.x) * (Max.y - Min.y);
	}

	public static List<Zone> Parse( string text )
	{
		var zones = new List<Zone>();
		var inZones = false;
		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line == "zone" ) { inZones = true; continue; }
			if ( line == "end" ) { inZones = false; continue; }
			if ( !inZones || line.Length == 0 || line.StartsWith( '#' ) ) continue;

			var p = line.Split( ',' ).Select( x => x.Trim() ).ToArray();
			if ( p.Length < 10 ) continue;
			float F( int i ) => float.TryParse( p[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0;
			zones.Add( new Zone( new Vector3( F( 2 ), F( 3 ), F( 4 ) ), new Vector3( F( 5 ), F( 6 ), F( 7 ) ), p[9] ) );
		}
		return zones;
	}
}
