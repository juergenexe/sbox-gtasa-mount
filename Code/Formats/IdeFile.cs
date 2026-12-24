namespace GtaSa.Formats;

/// <summary>
/// Item definition (.ide) text files: which texture dictionary each model uses, what kind of model it is,
/// its flags, and the txd parent links ("txdp").
///
/// Sections start with a keyword line and end with "end". Fields are comma separated:
///   objs:  id, model, txd, drawDistance, flags                 (older forms have a mesh count; flags are last)
///   tobj:  id, model, txd, drawDistance, flags, timeOn, timeOff
///   anim:  id, model, txd, animFile, drawDistance, flags
///   peds:  id, model, txd, pedType, stats, animGroup, carsMask, flags, animFile, radio1, radio2, voiceType, voice1, voice2
///   cars / weap / hier: id, model, txd, ...
///   txdp:  childTxd, parentTxd
/// </summary>
public static class IdeFile
{
	public sealed record ModelDef( int Id, string Model, string Txd, string Kind, string Source, uint Flags )
	{
		/// <summary>IDE object flag 0x200000: the game draws this model with backface culling off.</summary>
		public bool DoubleSided => (Flags & 0x200000) != 0;

		/// <summary>tobj only: hours the model is visible, start inclusive, end exclusive. Null for always.</summary>
		public (int On, int Off)? Time { get; init; }

		/// <summary>peds only.</summary>
		public string PedType { get; init; }
		public string AnimGroup { get; init; }
		public string Voice { get; init; }

		/// <summary>cars only: car, bike, boat, heli, plane, mtruck, quad, trailer, bmx, train.</summary>
		public string VehicleType { get; init; }
		public string HandlingId { get; init; }
		public string GameName { get; init; }
		/// <summary>cars only: model id of a separate wheel, or -1 when the car's own wheel is used.</summary>
		public int WheelId { get; init; } = -1;
		/// <summary>cars only: wheel diameters in metres.</summary>
		public float WheelScaleFront { get; init; }
		public float WheelScaleRear { get; init; }

		public bool VisibleAt( int hour )
		{
			if ( Time is not { } t || t.On == t.Off ) return true;
			return t.On < t.Off ? hour >= t.On && hour < t.Off : hour >= t.On || hour < t.Off;
		}
	}

	static float ParseFloat( string s ) =>
		float.TryParse( s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0;

	public static void Parse( string text, string sourceName, Dictionary<string, ModelDef> models, Dictionary<int, ModelDef> byId, Dictionary<string, string> txdParents )
	{
		string section = null;

		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw;
			var hash = line.IndexOf( '#' );
			if ( hash >= 0 ) line = line[..hash];
			line = line.Trim();
			if ( line.Length == 0 ) continue;

			if ( section is null )
			{
				section = line.ToLowerInvariant();
				continue;
			}

			if ( line.Equals( "end", StringComparison.OrdinalIgnoreCase ) )
			{
				section = null;
				continue;
			}

			// The game reads these with whitespace and commas alike (dodo's line misses a comma).
			var p = line.Split( [',', ' ', '\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );

			if ( section == "txdp" )
			{
				if ( p.Length >= 2 ) txdParents.TryAdd( p[0], p[1] );
				continue;
			}

			if ( section is not ("objs" or "tobj" or "anim" or "weap" or "hier" or "cars" or "peds") || p.Length < 3 )
				continue;

			int.TryParse( p[0], out var id );

			var kind = section switch
			{
				"cars" => "vehicles",
				"peds" => "peds",
				"weap" => "weapons",
				"hier" => "cutscene",
				_ => "objects",
			};

			uint flags = 0;
			var flagField = section switch
			{
				"objs" => p[^1],
				"tobj" when p.Length >= 7 => p[^3],
				"anim" when p.Length >= 6 => p[5],
				_ => null,
			};
			if ( flagField is not null ) uint.TryParse( flagField, out flags );

			(int, int)? time = null;
			if ( section == "tobj" && p.Length >= 7 && int.TryParse( p[^2], out var on ) && int.TryParse( p[^1], out var off ) )
				time = (on, off);

			var def = new ModelDef( id, p[1], p[2], kind, sourceName, flags )
			{
				Time = time,
				PedType = section == "peds" && p.Length > 3 ? p[3] : null,
				AnimGroup = section == "peds" && p.Length > 5 ? p[5] : section == "cars" && p.Length > 6 ? p[6].ToLowerInvariant() : null,
				Voice = section == "peds" && p.Length > 12 ? p[12] : null,
				VehicleType = section == "cars" && p.Length > 3 ? p[3].ToLowerInvariant() : null,
				HandlingId = section == "cars" && p.Length > 4 ? p[4] : null,
				GameName = section == "cars" && p.Length > 5 ? p[5] : null,
				WheelId = section == "cars" && p.Length > 11 && int.TryParse( p[11], out var wheel ) ? wheel : -1,
				WheelScaleFront = section == "cars" && p.Length > 12 ? ParseFloat( p[12] ) : 0,
				WheelScaleRear = section == "cars" && p.Length > 13 ? ParseFloat( p[13] ) : 0,
			};

			models.TryAdd( def.Model, def );
			if ( id > 0 ) byId.TryAdd( id, def );
		}
	}
}

/// <summary>
/// data/animgrp.dat: named animation groups (walk styles). Each group is a header line
/// "name, ifpFile, type, count" followed by its animation names and "end".
/// The first four entries are walk, run, sprint and idle.
/// </summary>
public static class AnimGroupFile
{
	public sealed record Group( string Name, string Ifp, List<string> Anims )
	{
		string At( int i ) => i < Anims.Count ? Anims[i] : null;
		public string Walk => At( 0 );
		public string Run => At( 1 );
		public string Sprint => At( 2 );
		public string Idle => At( 3 );
	}

	public static Dictionary<string, Group> Parse( string text )
	{
		var groups = new Dictionary<string, Group>( StringComparer.OrdinalIgnoreCase );
		Group current = null;

		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw;
			var hash = line.IndexOf( '#' );
			if ( hash >= 0 ) line = line[..hash];
			line = line.Trim();
			if ( line.Length == 0 ) continue;

			if ( current is null )
			{
				var p = line.Split( ',', StringSplitOptions.TrimEntries );
				if ( p.Length < 2 ) continue;
				current = new Group( p[0], p[1], new List<string>() );
				continue;
			}

			if ( line.Equals( "end", StringComparison.OrdinalIgnoreCase ) )
			{
				groups.TryAdd( current.Name, current );
				current = null;
				continue;
			}

			current.Anims.Add( line.Split( ',' )[0].Trim() );
		}

		return groups;
	}
}

/// <summary>
/// data/carcols.dat: the colour table ("col"), and each car's possible paint jobs as pairs of indices into it
/// ("car"; "car4" lists four colours per job, of which the first two are the body's).
/// </summary>
public static class CarColsFile
{
	public static (List<Color> Palette, Dictionary<string, List<(int Primary, int Secondary)>> Cars) Parse( string text )
	{
		var palette = new List<Color>();
		var cars = new Dictionary<string, List<(int, int)>>( StringComparer.OrdinalIgnoreCase );
		string section = null;

		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw;
			var hash = line.IndexOf( '#' );
			if ( hash >= 0 ) line = line[..hash];
			line = line.Trim();
			if ( line.Length == 0 ) continue;
			if ( line is "col" or "car" or "car4" ) { section = line; continue; }
			if ( line == "end" ) { section = null; continue; }

			var parts = line.Split( new[] { ',', ' ', '\t', '.' }, StringSplitOptions.RemoveEmptyEntries );
			if ( section == "col" && parts.Length >= 3 && byte.TryParse( parts[0], out var r ) && byte.TryParse( parts[1], out var g ) && byte.TryParse( parts[2], out var b ) )
				palette.Add( new Color( r / 255f, g / 255f, b / 255f ) );
			else if ( section is "car" or "car4" && parts.Length >= 3 )
			{
				var step = section == "car4" ? 4 : 2;
				var jobs = new List<(int, int)>();
				for ( var i = 1; i + 1 < parts.Length; i += step )
					if ( int.TryParse( parts[i], out var a ) && int.TryParse( parts[i + 1], out var c ) ) jobs.Add( (a, c) );
				if ( jobs.Count > 0 ) cars[parts[0]] = jobs;
			}
		}
		return (palette, cars);
	}
}
