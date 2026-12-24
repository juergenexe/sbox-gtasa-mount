using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// One of San Andreas' bitmap fonts: a 512x512 texture of 16 x 13 cells, 32 x 40 pixels each, with the
/// proportional widths from data/fonts.dat. Each texture holds two fonts: the main one, and a "subfont"
/// from cell 144 on (Pricedown under the subtitle font, the menu font under the gothic one) that only has
/// digits, a colon, capitals and a few accents.
/// </summary>
internal sealed class GtaFont
{
	const int Cells = 208;
	const float CellWidth = 32, CellHeight = 40;

	readonly Texture[] _glyphs = new Texture[Cells];
	readonly int[] _widths;
	readonly bool _subfont;

	GtaFont( Texture[] glyphs, int[] widths, bool subfont )
	{
		_glyphs = glyphs;
		_widths = widths;
		_subfont = subfont;
	}

	public static GtaFont Create( TxdTexture texture, int[] widths, bool subfont, Texture[] sharedGlyphs = null )
	{
		var glyphs = sharedGlyphs ?? Slice( texture );
		return glyphs is null ? null : new GtaFont( glyphs, widths, subfont );
	}

	/// <summary>Cut the font texture into one small texture per cell, since the HUD painter draws whole textures.</summary>
	public static Texture[] Slice( TxdTexture texture )
	{
		if ( texture is null || texture.Width != 512 || texture.Height != 512 ) return null;
		var rgba = texture.DecodeRgba();
		var glyphs = new Texture[Cells];
		var cell = new byte[32 * 40 * 4];

		for ( var c = 0; c < Cells; c++ )
		{
			var cx = (c % 16) * 32;
			var cy = (c / 16) * 40;
			Array.Clear( cell );
			for ( var y = 0; y < 40 && cy + y < 512; y++ )
				Buffer.BlockCopy( rgba, ((cy + y) * 512 + cx) * 4, cell, y * 32 * 4, 32 * 4 );
			glyphs[c] = Texture.Create( 32, 40 ).WithData( cell ).Finish();
		}

		return glyphs;
	}

	/// <summary>Which cell draws a character, as the game's own font code picks it.</summary>
	int Cell( char ch )
	{
		var c = ch - 32;
		if ( c < 0 || c >= 96 ) return 0;
		if ( !_subfont ) return c;

		return c switch
		{
			>= 16 and <= 26 => c + 128,           // digits and ':'
			>= 33 and <= 58 => c + 122,           // A-Z
			>= 65 and <= 90 => c + 90,            // a-z, drawn as capitals
			4 => 93,                              // $
			_ => c,
		};
	}

	/// <summary>Width of a string at a glyph height in pixels.</summary>
	public float Measure( string text, float height, float stretch = 1 )
	{
		var scale = height / CellHeight;
		var width = 0f;
		foreach ( var ch in text ) width += _widths[Cell( ch )] * scale * stretch;
		return width;
	}

	/// <summary>
	/// Draw a line of text with its top left at <paramref name="position"/>, <paramref name="height"/> pixels high.
	/// <paramref name="stretch"/> widens it, as the game draws Pricedown. An outline is drawn first if asked.
	/// </summary>
	public void Draw( Sandbox.Rendering.HudPainter hud, string text, Vector2 position, float height, Color color, float stretch = 1, float outline = 0, Color? outlineColor = null )
	{
		if ( outline > 0 )
		{
			var oc = (outlineColor ?? Color.Black).WithAlpha( (outlineColor ?? Color.Black).a * color.a );
			foreach ( var o in Offsets )
				DrawRun( hud, text, position + o * outline, height, oc, stretch );
		}

		DrawRun( hud, text, position, height, color, stretch );
	}

	static readonly Vector2[] Offsets = [new( -1, -1 ), new( 1, -1 ), new( -1, 1 ), new( 1, 1 ), new( -1, 0 ), new( 1, 0 ), new( 0, -1 ), new( 0, 1 )];

	void DrawRun( Sandbox.Rendering.HudPainter hud, string text, Vector2 position, float height, Color color, float stretch )
	{
		var scale = height / CellHeight;
		var x = position.x;
		foreach ( var ch in text )
		{
			var cell = Cell( ch );
			if ( ch != ' ' && _glyphs[cell] is { } glyph )
				hud.DrawTexture( glyph, new Rect( x, position.y, CellWidth * scale * stretch, height ), color );
			x += _widths[cell] * scale * stretch;
		}
	}
}

/// <summary>Everything the HUD draws with, read once from the game: fonts, icons and the radar map.</summary>
internal sealed class GtaHudAssets
{
	public GtaFont Subtitles, Pricedown, Gothic, Menu;
	public Texture Fist, RadarCentre, RadarNorth, Crosshair;
	readonly Dictionary<string, Texture> _blips = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, Texture> _icons = new( StringComparer.OrdinalIgnoreCase );
	readonly GtaSaMount _mount;

	/// <summary>The whole radar map, 12 x 12 tiles of 128 pixels, north at the top.</summary>
	public byte[] RadarMap;
	public const int RadarTiles = 12, RadarTileSize = 128, RadarSize = RadarTiles * RadarTileSize;

	static GtaHudAssets _current;

	public static GtaHudAssets Get()
	{
		if ( _current is not null ) return _current;
		if ( Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) is not GtaSaMount { IsMounted: true } mount ) return null;
		return _current = new GtaHudAssets( mount );
	}

	GtaHudAssets( GtaSaMount mount )
	{
		_mount = mount;
		var widths = mount.FontWidths();

		var fonts = mount.GetTxd( "fonts" );
		var font1 = fonts?.Textures.FirstOrDefault( t => t.Name.Equals( "font1", StringComparison.OrdinalIgnoreCase ) );
		var font2 = fonts?.Textures.FirstOrDefault( t => t.Name.Equals( "font2", StringComparison.OrdinalIgnoreCase ) );

		// fonts.dat lists the gothic font (font2) first, then the subtitle font (font1).
		if ( widths.Count >= 2 )
		{
			var glyphs1 = GtaFont.Slice( font1 );
			var glyphs2 = GtaFont.Slice( font2 );
			Subtitles = GtaFont.Create( font1, widths[1], false, glyphs1 );
			Pricedown = GtaFont.Create( font1, widths[1], true, glyphs1 );
			Gothic = GtaFont.Create( font2, widths[0], false, glyphs2 );
			Menu = GtaFont.Create( font2, widths[0], true, glyphs2 );
		}

		Fist = Hud( "fist" );
		RadarCentre = Hud( "radar_centre" );
		RadarNorth = Hud( "radar_north" );
		Crosshair = MirroredFourWays( "hud", "siteM16" );

		RadarMap = BuildRadarMap( mount );
	}

	Texture Hud( string name ) => Texture( "hud", name );

	/// <summary>The game stores its crosshair as one corner and draws it four times mirrored: put the four together.</summary>
	Texture MirroredFourWays( string txd, string name )
	{
		var tex = _mount.GetTxd( txd )?.Textures.FirstOrDefault( t => t.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		if ( tex is null ) return null;
		var rgba = tex.DecodeRgba();
		int w = tex.Width, h = tex.Height;
		var full = new byte[w * 2 * h * 2 * 4];
		for ( var y = 0; y < h * 2; y++ )
		{
			for ( var x = 0; x < w * 2; x++ )
			{
				var sx = x < w ? x : w * 2 - 1 - x;
				var sy = y < h ? y : h * 2 - 1 - y;
				Array.Copy( rgba, (sy * w + sx) * 4, full, (y * w * 2 + x) * 4, 4 );
			}
		}
		return global::Sandbox.Texture.Create( w * 2, h * 2 ).WithData( full ).Finish();
	}

	Texture Texture( string txd, string name )
	{
		var tex = _mount.GetTxd( txd )?.Textures.FirstOrDefault( t => t.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		if ( tex is null ) return null;
		return global::Sandbox.Texture.Create( tex.Width, tex.Height ).WithData( tex.DecodeRgba() ).Finish();
	}

	/// <summary>A radar blip from hud.txd, such as radar_gangG or radar_police.</summary>
	public Texture Blip( string name )
	{
		if ( !_blips.TryGetValue( name, out var tex ) ) _blips[name] = tex = Hud( name );
		return tex;
	}

	/// <summary>A weapon's HUD icon: "&lt;model&gt;icon" in the weapon's own txd.</summary>
	public Texture WeaponIcon( string model )
	{
		if ( string.IsNullOrEmpty( model ) ) return Fist;
		if ( !_icons.TryGetValue( model, out var tex ) )
			_icons[model] = tex = Texture( model, $"{model}icon" ) ?? Texture( "hud", $"{model}icon" );
		return tex;
	}

	/// <summary>The radar map enlarged twice over with smooth (Catmull-Rom) filtering, for the HD radar and map.</summary>
	public const int SharpSize = RadarSize * 2;
	byte[] _sharp;
	bool _sharpStarted;
	Texture _mapTexture;

	/// <summary>The enlarged map, or null while it's still being made (it takes a moment, off the main thread).</summary>
	public byte[] SharpMap()
	{
		if ( _sharp is not null || _sharpStarted || RadarMap is null ) return _sharp;
		_sharpStarted = true;
		var source = RadarMap;
		_ = GameTask.RunInThreadAsync( () => { _sharp = Enlarge( source, RadarSize ); } );
		return null;
	}

	/// <summary>The whole map as one texture, sharp when the enlarged copy is ready.</summary>
	public Texture MapTexture()
	{
		if ( _mapTexture is not null && (_mapTexture.Width == SharpSize || _sharp is null) ) return _mapTexture;
		var sharp = SharpMap();
		var size = sharp is not null ? SharpSize : RadarSize;
		_mapTexture?.Dispose();
		_mapTexture = global::Sandbox.Texture.Create( size, size ).WithData( sharp ?? RadarMap ).WithMips().Finish();
		return _mapTexture;
	}

	static byte[] Enlarge( byte[] src, int size )
	{
		var w = size * 2;
		var across = new float[size * w * 4];
		// Across first, then down: four samples each way.
		for ( var y = 0; y < size; y++ )
			for ( var x = 0; x < w; x++ )
			{
				var sx = (x + 0.5f) / 2 - 0.5f;
				var x0 = (int)MathF.Floor( sx );
				var t = sx - x0;
				for ( var c = 0; c < 4; c++ )
				{
					float v = 0;
					for ( var k = -1; k <= 2; k++ )
					{
						var xi = Math.Clamp( x0 + k, 0, size - 1 );
						v += src[(y * size + xi) * 4 + c] * CatmullRom( k - t );
					}
					across[(y * w + x) * 4 + c] = v;
				}
			}

		var dst = new byte[w * w * 4];
		for ( var y = 0; y < w; y++ )
		{
			var sy = (y + 0.5f) / 2 - 0.5f;
			var y0 = (int)MathF.Floor( sy );
			var t = sy - y0;
			for ( var x = 0; x < w; x++ )
				for ( var c = 0; c < 4; c++ )
				{
					float v = 0;
					for ( var k = -1; k <= 2; k++ )
					{
						var yi = Math.Clamp( y0 + k, 0, size - 1 );
						v += across[(yi * w + x) * 4 + c] * CatmullRom( k - t );
					}
					dst[(y * w + x) * 4 + c] = (byte)Math.Clamp( v + 0.5f, 0, 255 );
				}
		}
		return dst;
	}

	static float CatmullRom( float x )
	{
		x = MathF.Abs( x );
		if ( x < 1 ) return 1.5f * x * x * x - 2.5f * x * x + 1;
		if ( x < 2 ) return -0.5f * x * x * x + 2.5f * x * x - 4 * x + 2;
		return 0;
	}

	static byte[] BuildRadarMap( GtaSaMount mount )
	{
		var map = new byte[RadarSize * RadarSize * 4];
		for ( var tile = 0; tile < RadarTiles * RadarTiles; tile++ )
		{
			var name = $"radar{tile:00}";
			var tex = mount.GetTxd( name )?.Textures.FirstOrDefault();
			if ( tex is null || tex.Width != RadarTileSize || tex.Height != RadarTileSize ) continue;
			var rgba = tex.DecodeRgba();
			var ox = (tile % RadarTiles) * RadarTileSize;
			var oy = (tile / RadarTiles) * RadarTileSize;
			for ( var y = 0; y < RadarTileSize; y++ )
				Buffer.BlockCopy( rgba, y * RadarTileSize * 4, map, ((oy + y) * RadarSize + ox) * 4, RadarTileSize * 4 );
		}
		return map;
	}
}
