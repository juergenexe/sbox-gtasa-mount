namespace GtaSa.Formats;

/// <summary>
/// The game's population cycle: who and what is about where and when.
/// <list type="bullet">
/// <item>data/popcycle.dat: for each of the 20 zone types (business, countryside, gangland, beach, ...), weekday and
/// weekend, every two hours: how many peds and cars at most, how many of them dealers, gang members and cops (as
/// percentages), and how the rest split over the 18 population groups (workers, business people, clubbers, ...).</item>
/// <item>data/cargrp.dat: the cars of each group (the 18, then the gangs, dealers and boats).</item>
/// <item>data/pedgrp.dat: the people of each group, some with their own San Fierro and Las Venturas lines.</item>
/// <item>The zone types themselves are set by the mission script (opcode 0767: zone name, type), not a data file.</item>
/// </list>
/// </summary>
public sealed class PopCycleFile
{
	public const int ZoneTypes = 20, Slots = 12, Groups = 18, Gangs = 10;

	/// <summary>The zone types in popcycle.dat's (and the script's) order.</summary>
	public static readonly string[] ZoneTypeNames =
	[
		"business", "desert", "entertainment", "countryside", "residential_rich", "residential_average", "residential_poor",
		"gangland", "beach", "shopping", "park", "industry", "entertainment_busy", "shopping_busy", "shopping_posh",
		"residential_rich_secluded", "airport", "golf_club", "out_of_town_factory", "airport_runway",
	];

	/// <summary>One row: the most peds and cars, then dealers, gang, cops and other (percent), then the 18 groups' shares.</summary>
	public readonly record struct Row( int Peds, int Cars, float Dealers, float Gang, float Cops, float Other, float[] Shares );

	/// <summary>[zone type, weekend (0/1), two-hour slot].</summary>
	public Row[,,] Rows { get; } = new Row[ZoneTypes, 2, Slots];

	/// <summary>cargrp.dat's lines: the 18 groups, gangs 1-10, dealers, boats (and the cheats).</summary>
	public List<List<string>> CarGroups { get; } = new();

	/// <summary>pedgrp.dat by group: Los Santos, San Fierro and Las Venturas (a group with one line uses it everywhere).</summary>
	public List<List<string>[]> PedGroups { get; } = new();

	public Row At( int zoneType, float hour, bool weekend = false ) =>
		Rows[Math.Clamp( zoneType, 0, ZoneTypes - 1 ), weekend ? 1 : 0, Math.Clamp( (int)(hour / 2) % Slots, 0, Slots - 1 )];

	public static PopCycleFile Parse( string popcycle, string cargrp, string pedgrp )
	{
		var file = new PopCycleFile();

		var row = 0;
		foreach ( var raw in popcycle.Split( '\n' ) )
		{
			var line = Strip( raw, "//" );
			if ( line.Length == 0 ) continue;
			var n = line.Split( (char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries )
				.Select( x => float.TryParse( x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0 ).ToArray();
			if ( n.Length < 6 + Groups || row >= ZoneTypes * 2 * Slots ) continue;

			var shares = n[6..(6 + Groups)];
			file.Rows[row / (2 * Slots), row / Slots % 2, row % Slots] = new Row( (int)n[0], (int)n[1], n[2], n[3], n[4], n[5], shares );
			row++;
		}

		foreach ( var raw in cargrp.Split( '\n' ) )
		{
			var names = Names( Strip( raw, "#" ) );
			if ( names.Count > 0 ) file.CarGroups.Add( names );
		}

		// Each line ends in its group's name; the cities' own versions follow the first, as "(SF)" and "(VEGAS)" or
		// just the same name again.
		var byName = new Dictionary<string, List<List<string>>>();
		var order = new List<string>();
		foreach ( var raw in pedgrp.Split( '\n' ) )
		{
			var hash = raw.IndexOf( '#' );
			var names = Names( hash < 0 ? raw : raw[..hash] );
			if ( names.Count == 0 ) continue;
			var label = hash < 0 ? "" : raw[(hash + 1)..].Trim();
			var paren = label.IndexOf( '(' );
			var group = (label.StartsWith( "POPCYCLE_GROUP_" ) && paren > 0 ? label[..paren] : label).Trim().ToUpperInvariant();
			if ( !byName.TryGetValue( group, out var lines ) ) { byName[group] = lines = new(); order.Add( group ); }
			lines.Add( names );
		}
		foreach ( var group in order )
		{
			var lines = byName[group];
			file.PedGroups.Add( [lines[0], lines.Count > 1 ? lines[1] : lines[0], lines.Count > 2 ? lines[2] : lines[0]] );
		}

		return file;
	}

	/// <summary>The zone types the mission script gives the map's zones (0767: zone name, type).</summary>
	public static Dictionary<string, int> ZoneTypesFromScript( byte[] scm )
	{
		var types = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i + 16 < scm.Length; i++ )
		{
			if ( scm[i] != 0x67 || scm[i + 1] != 0x07 || scm[i + 2] != 0x09 ) continue;

			var nameEnd = Array.IndexOf<byte>( scm, 0, i + 3, 8 );
			var name = System.Text.Encoding.ASCII.GetString( scm, i + 3, (nameEnd < 0 ? i + 11 : nameEnd) - (i + 3) );
			if ( name.Length < 2 || !name.All( c => char.IsAsciiLetterUpper( c ) || char.IsAsciiDigit( c ) || c == '_' ) ) continue;

			var type = scm[i + 11] switch
			{
				4 => (int?)(sbyte)scm[i + 12],
				5 => BitConverter.ToInt16( scm, i + 12 ),
				1 => BitConverter.ToInt32( scm, i + 12 ),
				_ => null,
			};
			// The first is the one the game starts with.
			if ( type is >= 0 and < ZoneTypes ) types.TryAdd( name, type.Value );
		}
		return types;
	}

	static string Strip( string line, string comment )
	{
		var at = line.IndexOf( comment, StringComparison.Ordinal );
		return (at < 0 ? line : line[..at]).Trim();
	}

	static List<string> Names( string line ) => line.Split( ',' ).Select( x => x.Trim().ToLowerInvariant() ).Where( x => x.Length > 0 ).ToList();
}
