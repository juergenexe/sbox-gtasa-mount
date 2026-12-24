namespace GtaSa;

/// <summary>
/// Shapes and text for the HD HUD, drawn at screen resolution so they stay sharp at any size: smooth discs,
/// rings, stars and the radar arrow are made once as large anti-aliased textures, and text uses Sandbox's own
/// font renderer instead of the game's small bitmap fonts.
/// </summary>
internal static class HudKit
{
	public const string Display = "Poppins";
	public const string Body = "Inter";

	static Texture _disc, _ring, _star, _starOutline, _arrowShape, _glow;

	/// <summary>A filled circle with a soft edge.</summary>
	public static Texture Disc => _disc ??= Shape( 128, ( x, y ) => 1 - Length( x, y ) );

	/// <summary>A thin circle outline.</summary>
	public static Texture Ring => _ring ??= Shape( 512, ( x, y ) => 0.018f - MathF.Abs( Length( x, y ) - 0.975f ) );

	/// <summary>A five-pointed star.</summary>
	public static Texture Star => _star ??= Shape( 128, ( x, y ) => -StarDistance( x, y ) );

	/// <summary>The outline of a five-pointed star.</summary>
	public static Texture StarOutline => _starOutline ??= Shape( 128, ( x, y ) => 0.07f - MathF.Abs( StarDistance( x, y ) + 0.05f ) );

	/// <summary>An arrowhead pointing up, for the player on the radar and map.</summary>
	public static Texture Arrow => _arrowShape ??= Shape( 128, ArrowDistance );

	/// <summary>A blurred disc, for soft shadows and glows.</summary>
	public static Texture Glow => _glow ??= Shape( 128, ( x, y ) => { var d = MathF.Min( Length( x, y ), 1 ); return (1 - d) * (1 - d); }, alpha: true );

	static float Length( float x, float y ) => MathF.Sqrt( x * x + y * y );

	/// <summary>
	/// A white shape with alpha from a signed distance: positive inside, negative outside, in units where the
	/// texture spans -1 to 1. One texel of fade gives a clean edge however large it is drawn. With
	/// <paramref name="alpha"/> the function gives the opacity itself.
	/// </summary>
	static Texture Shape( int size, Func<float, float, float> inside, bool alpha = false )
	{
		var data = new byte[size * size * 4];
		var texel = 2f / size;
		for ( var py = 0; py < size; py++ )
		{
			for ( var px = 0; px < size; px++ )
			{
				var x = (px + 0.5f) / size * 2 - 1;
				var y = (py + 0.5f) / size * 2 - 1;
				var d = inside( x, y );
				var a = alpha ? Math.Clamp( d, 0, 1 ) : Math.Clamp( d / texel + 0.5f, 0, 1 );
				var o = (py * size + px) * 4;
				data[o] = data[o + 1] = data[o + 2] = 255;
				data[o + 3] = (byte)(a * 255);
			}
		}
		return Texture.Create( size, size ).WithData( data ).WithMips().Finish();
	}

	/// <summary>Signed distance to a five-pointed star (negative inside), point up.</summary>
	static float StarDistance( float x, float y )
	{
		// Folded into one point's wedge: the star's edge is a line from the tip to the inner corner.
		const float outer = 0.95f, inner = 0.4f;
		var angle = MathF.Atan2( x, -y );
		var r = Length( x, y );
		var wedge = MathF.PI * 2 / 5;
		var a = MathF.Abs( ((angle % wedge) + wedge) % wedge - wedge / 2 );
		var p = new Vector2( MathF.Sin( a ), MathF.Cos( a ) ) * r;
		var tip = new Vector2( 0, outer );
		var half = wedge / 2;
		var corner = new Vector2( MathF.Sin( half ), MathF.Cos( half ) ) * inner;
		var edge = corner - tip;
		var normal = new Vector2( edge.y, -edge.x ).Normal;
		var d = Vector2.Dot( p - tip, normal );
		return -d;
	}

	static float ArrowDistance( float x, float y )
	{
		// A chevron: tip at the top, two back corners and a notch in the middle of the back.
		var p = new Vector2( MathF.Abs( x ), y );
		var left = DistanceToLine( p, new Vector2( 0, -0.9f ), new Vector2( 0.7f, 0.8f ) );
		var notch = DistanceToLine( p, new Vector2( 0.7f, 0.8f ), new Vector2( 0, 0.4f ) );
		return MathF.Min( left, notch );
	}

	/// <summary>Distance to the left of a line from a to b (positive on the inside of a clockwise outline).</summary>
	static float DistanceToLine( Vector2 p, Vector2 a, Vector2 b )
	{
		var e = (b - a).Normal;
		return e.x * (p.y - a.y) - e.y * (p.x - a.x);
	}

	// ----- text -------------------------------------------------------------------------------------------

	public static TextRendering.Scope Text( string text, float size, Color color, string font = Display, int weight = 800, bool italic = false, float outline = 0, float shadow = 0, float spacing = 0 )
	{
		var scope = new TextRendering.Scope( text, color, size, font, weight );
		scope.FontItalic = italic;
		scope.LetterSpacing = spacing;
		if ( outline > 0 )
		{
			scope.Outline = new TextRendering.Outline { Enabled = true, Size = outline, Color = Color.Black.WithAlpha( 0.9f * color.a ) };
		}
		if ( shadow > 0 )
		{
			scope.Shadow = new TextRendering.Shadow { Enabled = true, Size = shadow * 2, Offset = new Vector2( 0, shadow ), Color = Color.Black.WithAlpha( 0.6f * color.a ) };
		}
		return scope;
	}

	/// <summary>Draw text with one corner or edge at a point, as <paramref name="flags"/> says.</summary>
	public static Vector2 Draw( Sandbox.Rendering.HudPainter hud, TextRendering.Scope scope, Vector2 at, TextFlag flags )
	{
		hud.DrawText( scope, at, flags | TextFlag.SingleLine | TextFlag.DontClip );
		return scope.Measure();
	}

	// ----- shapes -----------------------------------------------------------------------------------------

	/// <summary>A rounded rectangle, optionally with a border.</summary>
	public static void Box( Sandbox.Rendering.HudPainter hud, Rect rect, Color color, float radius, float border = 0, Color? borderColor = null )
	{
		hud.DrawRect( rect, color, new Vector4( radius ), new Vector4( border ), borderColor ?? Color.Transparent );
	}

	/// <summary>A soft drop shadow under a rectangle.</summary>
	public static void Shadow( Sandbox.Rendering.HudPainter hud, Rect rect, float radius, float alpha = 0.45f )
	{
		var r = rect.Grow( radius );
		hud.DrawRect( r, Color.Black.WithAlpha( alpha * 0.35f ), new Vector4( radius * 1.5f ), default, default );
		hud.DrawRect( rect.Grow( radius * 0.4f ), Color.Black.WithAlpha( alpha * 0.5f ), new Vector4( radius ), default, default );
	}

	public static void Image( Sandbox.Rendering.HudPainter hud, Texture texture, Vector2 center, float size, Color color )
	{
		hud.DrawTexture( texture, new Rect( center - size / 2, new Vector2( size ) ), color );
	}

	/// <summary>Draw a texture turned by <paramref name="degrees"/> about its centre.</summary>
	public static void Rotated( Sandbox.Rendering.HudPainter hud, Texture texture, Vector2 center, float size, float degrees, Color color )
	{
		hud.SetMatrix( Matrix.CreateRotationZ( degrees, new Vector3( center.x, center.y, 0 ) ) );
		hud.DrawTexture( texture, new Rect( center - size / 2, new Vector2( size ) ), color );
		hud.SetMatrix( Matrix.Identity );
	}
}
