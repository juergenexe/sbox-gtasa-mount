using System.Globalization;

namespace GtaSa.Formats;

/// <summary>
/// data/timecyc.dat: the sky, light, fog and colour filter for each weather at 8 times of day
/// (midnight, 5am, 6am, 7am, midday, 7pm, 8pm, 10pm). A weather starts with a "//////////// NAME" line,
/// followed by its 8 rows of 51 numbers:
///   ambient rgb, object ambient rgb, (unused) direct rgb, sky top rgb, sky bottom rgb, sun core rgb,
///   sun corona rgb, sun size, sprite size, sprite brightness, shadow, light shadow, pole shadow,
///   far clip, fog start, light on ground, low clouds rgb, bottom clouds rgb, water rgba,
///   filter 1 alpha + rgb, filter 2 alpha + rgb, cloud alpha, intensity limit, water fog alpha.
/// </summary>
public static class TimeCycFile
{
	public static readonly int[] Hours = [0, 5, 6, 7, 12, 19, 20, 22];

	public record struct Keyframe(
		Color Ambient, Color SkyTop, Color SkyBottom, Color SunCore, Color SunCorona, float SunSize,
		float FarClip, float FogStart, Color LowClouds, Color BottomClouds, Color Water,
		Color Filter1, Color Filter2, float CloudAlpha )
	{
		public static Keyframe Lerp( in Keyframe a, in Keyframe b, float t ) => new(
			Color.Lerp( a.Ambient, b.Ambient, t ), Color.Lerp( a.SkyTop, b.SkyTop, t ), Color.Lerp( a.SkyBottom, b.SkyBottom, t ),
			Color.Lerp( a.SunCore, b.SunCore, t ), Color.Lerp( a.SunCorona, b.SunCorona, t ), a.SunSize.LerpTo( b.SunSize, t ),
			a.FarClip.LerpTo( b.FarClip, t ), a.FogStart.LerpTo( b.FogStart, t ), Color.Lerp( a.LowClouds, b.LowClouds, t ),
			Color.Lerp( a.BottomClouds, b.BottomClouds, t ), Color.Lerp( a.Water, b.Water, t ),
			Color.Lerp( a.Filter1, b.Filter1, t ), Color.Lerp( a.Filter2, b.Filter2, t ), a.CloudAlpha.LerpTo( b.CloudAlpha, t ) );
	}

	public sealed record Weather( string Name, Keyframe[] Keys )
	{
		/// <summary>The weather at a time of day, 0 to 24, blended between the two nearest rows.</summary>
		public Keyframe At( float hour )
		{
			hour = ((hour % 24) + 24) % 24;
			for ( var i = 0; i < Hours.Length; i++ )
			{
				var from = Hours[i];
				var to = i + 1 < Hours.Length ? Hours[i + 1] : 24;
				if ( hour < from || hour >= to ) continue;
				return Keyframe.Lerp( Keys[i], Keys[(i + 1) % Keys.Length], (hour - from) / (to - from) );
			}
			return Keys[0];
		}
	}

	public static List<Weather> Parse( string text )
	{
		var result = new List<Weather>();
		string name = null;
		var rows = new List<Keyframe>();

		void Flush()
		{
			if ( name is not null && rows.Count == Hours.Length ) result.Add( new Weather( name, rows.ToArray() ) );
			rows = new List<Keyframe>();
		}

		foreach ( var raw in text.Split( '\n' ) )
		{
			var line = raw.Trim();
			if ( line.StartsWith( "////////////" ) )
			{
				Flush();
				name = line.Trim( '/', ' ' );
				continue;
			}
			if ( line.Length == 0 || line.StartsWith( "//" ) || name is null ) continue;

			var n = line.Split( (char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries )
				.Select( s => float.TryParse( s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : 0f )
				.ToList();
			if ( n.Count < 40 ) continue;
			while ( n.Count < 51 ) n.Add( 0 );

			Color Rgb( int at ) => new( n[at] / 255f, n[at + 1] / 255f, n[at + 2] / 255f );
			Color Argb( int at ) => new( n[at + 1] / 255f, n[at + 2] / 255f, n[at + 3] / 255f, n[at] / 255f );

			rows.Add( new Keyframe(
				Ambient: Rgb( 0 ), SkyTop: Rgb( 9 ), SkyBottom: Rgb( 12 ), SunCore: Rgb( 15 ), SunCorona: Rgb( 18 ),
				SunSize: n[21], FarClip: n[27], FogStart: n[28], LowClouds: Rgb( 30 ), BottomClouds: Rgb( 33 ),
				Water: new Color( n[36] / 255f, n[37] / 255f, n[38] / 255f, n[39] / 255f ),
				Filter1: Argb( 40 ), Filter2: Argb( 44 ), CloudAlpha: n[48] / 255f ) );
		}

		Flush();
		return result;
	}
}
