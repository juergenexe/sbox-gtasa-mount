namespace GtaSa.Formats;

/// <summary>
/// RenderWare texture dictionary (.txd), PC Direct3D 8 and Direct3D 9 natives.
/// PS2 / Xbox / mobile dictionaries are skipped.
///
/// Texture Native struct (PC):
///   uint32   platform        8 = D3D8 (GTA III/VC style), 9 = D3D9 (San Andreas)
///   uint8    filter mode
///   uint8    addressing      U in the low nibble, V in the high nibble
///   uint16   padding
///   char[32] name
///   char[32] mask name
///   uint32   raster format   (format bits &amp; 0xF00, 0x1000 mipmaps, 0x2000 PAL8, 0x4000 PAL4)
///   uint32   D3D9: D3DFORMAT or FourCC ("DXT1"...); D3D8: has alpha
///   uint16   width, height
///   uint8    depth, mip levels, raster type
///   uint8    D3D9: flags (1 alpha, 2 cube, 4 auto mips, 8 compressed); D3D8: DXT number or 0
///   [palette, 16 or 256 RGBA entries]
///   per mip level: uint32 size, data
/// </summary>
public sealed class TxdFile
{
	public List<TxdTexture> Textures { get; } = new();

	public TxdTexture Find( string name )
	{
		foreach ( var t in Textures )
			if ( t.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) return t;
		return null;
	}

	public static TxdFile Parse( byte[] data )
	{
		var txd = new TxdFile();
		var root = RwChunk.Read( data, 0 );
		if ( root.Type != RwId.TextureDictionary )
			throw new InvalidDataException( $"Not a texture dictionary (chunk 0x{root.Type:X})" );

		foreach ( var chunk in root.Children( data ) )
		{
			if ( chunk.Type != RwId.TextureNative ) continue;

			var st = chunk.FirstChild( data, RwId.Struct );
			if ( st is null ) continue;

			var tex = TxdTexture.TryParse( data, st.Value );
			if ( tex is not null ) txd.Textures.Add( tex );
		}

		return txd;
	}
}

public enum TxdEncoding { Dxt1, Dxt3, Dxt5, Bgra8888, Bgrx888, Rgb565, Argb1555, Xrgb1555, Argb4444, Lum8, Pal8, Pal4 }

public sealed class TxdTexture
{
	public string Name { get; private init; }
	public string MaskName { get; private init; }
	public int Width { get; private init; }
	public int Height { get; private init; }
	public TxdEncoding Encoding { get; private init; }
	public bool ClampU { get; private init; }
	public bool ClampV { get; private init; }

	byte[] _level0;
	byte[] _palette;

	internal static TxdTexture TryParse( byte[] data, RwChunk st )
	{
		var r = new RwReader( data, st );

		var platform = r.U32();
		if ( platform != 8 && platform != 9 ) return null;

		r.U8(); // filter mode
		var addressing = r.U8();
		r.U16();

		var name = r.FixedString( 32 );
		var mask = r.FixedString( 32 );
		var raster = r.U32();
		var d3dFormat = r.U32();
		var width = r.U16();
		var height = r.U16();
		r.U8(); // depth
		var levels = r.U8();
		r.U8(); // raster type
		var flags = r.U8();

		if ( width == 0 || height == 0 || levels == 0 ) return null;

		TxdEncoding encoding;
		var paletteEntries = 0;

		if ( (raster & 0x2000) != 0 ) { encoding = TxdEncoding.Pal8; paletteEntries = 256; }
		else if ( (raster & 0x4000) != 0 ) { encoding = TxdEncoding.Pal4; paletteEntries = 16; }
		else if ( platform == 9 && (flags & 8) != 0 )
		{
			encoding = d3dFormat switch
			{
				0x31545844 => TxdEncoding.Dxt1, // "DXT1"
				0x33545844 => TxdEncoding.Dxt3, // "DXT3"
				0x32545844 => TxdEncoding.Dxt3, // "DXT2", premultiplied but same layout
				0x35545844 => TxdEncoding.Dxt5, // "DXT5"
				0x34545844 => TxdEncoding.Dxt5, // "DXT4"
				_ => throw new InvalidDataException( $"{name}: unsupported FourCC 0x{d3dFormat:X8}" ),
			};
		}
		else if ( platform == 8 && flags != 0 )
		{
			encoding = flags switch
			{
				1 => TxdEncoding.Dxt1,
				2 or 3 => TxdEncoding.Dxt3,
				_ => TxdEncoding.Dxt5,
			};
		}
		else
		{
			encoding = (raster & 0xF00) switch
			{
				0x100 => TxdEncoding.Argb1555,
				0x200 => TxdEncoding.Rgb565,
				0x300 => TxdEncoding.Argb4444,
				0x400 => TxdEncoding.Lum8,
				0x500 => TxdEncoding.Bgra8888,
				0x600 => TxdEncoding.Bgrx888,
				0xA00 => TxdEncoding.Xrgb1555,
				_ => throw new InvalidDataException( $"{name}: unsupported raster format 0x{raster:X}" ),
			};
		}

		byte[] palette = null;
		if ( paletteEntries > 0 )
			palette = r.Bytes( paletteEntries * 4 ).ToArray();

		var size = (int)r.U32();
		if ( size <= 0 || size > r.Remaining ) return null;
		var level0 = r.Bytes( size ).ToArray();

		return new TxdTexture
		{
			Name = name,
			MaskName = mask,
			Width = width,
			Height = height,
			Encoding = encoding,
			ClampU = (addressing & 0x0F) == 3,
			ClampV = (addressing >> 4) == 3,
			_level0 = level0,
			_palette = palette,
		};
	}

	/// <summary>Decode the top mip level to tightly packed RGBA8.</summary>
	public byte[] DecodeRgba()
	{
		var w = Width;
		var h = Height;
		var src = _level0;
		var dst = new byte[w * h * 4];

		switch ( Encoding )
		{
			case TxdEncoding.Dxt1:
			case TxdEncoding.Dxt3:
			case TxdEncoding.Dxt5:
				Dxt.Decode( Encoding, src, w, h, dst );
				break;

			case TxdEncoding.Pal8:
			case TxdEncoding.Pal4:
				for ( var i = 0; i < w * h; i++ )
				{
					int index;
					if ( Encoding == TxdEncoding.Pal8 )
						index = i < src.Length ? src[i] : 0;
					else
					{
						var b = (i >> 1) < src.Length ? src[i >> 1] : 0;
						index = (i & 1) == 0 ? b & 0xF : b >> 4;
					}
					// PC palettes are stored RGBA.
					Buffer.BlockCopy( _palette, index * 4, dst, i * 4, 4 );
				}
				break;

			default:
				var bpp = Encoding switch
				{
					TxdEncoding.Bgra8888 or TxdEncoding.Bgrx888 => 4,
					TxdEncoding.Lum8 => 1,
					_ => 2,
				};
				var pixels = Math.Min( w * h, src.Length / bpp );
				for ( var i = 0; i < pixels; i++ )
					DecodePixel( src.AsSpan( i * bpp, bpp ), dst.AsSpan( i * 4, 4 ) );
				break;
		}

		return dst;
	}

	void DecodePixel( ReadOnlySpan<byte> s, Span<byte> d )
	{
		switch ( Encoding )
		{
			case TxdEncoding.Bgra8888:
				d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = s[3];
				return;
			case TxdEncoding.Bgrx888:
				d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = 255;
				return;
			case TxdEncoding.Lum8:
				d[0] = d[1] = d[2] = s[0]; d[3] = 255;
				return;
		}

		var v = (ushort)(s[0] | (s[1] << 8));
		switch ( Encoding )
		{
			case TxdEncoding.Rgb565:
				d[0] = Expand( (v >> 11) & 31, 5 ); d[1] = Expand( (v >> 5) & 63, 6 ); d[2] = Expand( v & 31, 5 ); d[3] = 255;
				break;
			case TxdEncoding.Argb1555:
			case TxdEncoding.Xrgb1555:
				d[0] = Expand( (v >> 10) & 31, 5 ); d[1] = Expand( (v >> 5) & 31, 5 ); d[2] = Expand( v & 31, 5 );
				d[3] = Encoding == TxdEncoding.Xrgb1555 || (v & 0x8000) != 0 ? (byte)255 : (byte)0;
				break;
			case TxdEncoding.Argb4444:
				d[0] = Expand( (v >> 8) & 15, 4 ); d[1] = Expand( (v >> 4) & 15, 4 ); d[2] = Expand( v & 15, 4 ); d[3] = Expand( v >> 12, 4 );
				break;
		}
	}

	static byte Expand( int value, int bits ) => (byte)(value * 255 / ((1 << bits) - 1));
}

/// <summary>
/// BC1 / BC2 / BC3 block decompression to RGBA8.
/// </summary>
static class Dxt
{
	public static void Decode( TxdEncoding encoding, byte[] src, int width, int height, byte[] dst )
	{
		var blockSize = encoding == TxdEncoding.Dxt1 ? 8 : 16;
		var bw = Math.Max( 1, (width + 3) / 4 );
		var bh = Math.Max( 1, (height + 3) / 4 );

		Span<byte> colors = stackalloc byte[16];  // 4 colours, RGBA
		Span<byte> alphas = stackalloc byte[16];  // per pixel alpha
		Span<byte> palette = stackalloc byte[8];  // DXT5 alpha palette

		for ( var by = 0; by < bh; by++ )
		for ( var bx = 0; bx < bw; bx++ )
		{
			var offset = (by * bw + bx) * blockSize;
			if ( offset + blockSize > src.Length ) return;
			var block = src.AsSpan( offset, blockSize );

			var colorBlock = block;
			alphas.Fill( 255 );

			if ( encoding == TxdEncoding.Dxt3 )
			{
				for ( var i = 0; i < 16; i++ )
				{
					var nibble = (block[i >> 1] >> ((i & 1) * 4)) & 0xF;
					alphas[i] = (byte)(nibble * 17);
				}
				colorBlock = block[8..];
			}
			else if ( encoding == TxdEncoding.Dxt5 )
			{
				palette[0] = block[0];
				palette[1] = block[1];
				if ( palette[0] > palette[1] )
				{
					for ( var i = 1; i < 7; i++ )
						palette[i + 1] = (byte)(((7 - i) * palette[0] + i * palette[1]) / 7);
				}
				else
				{
					for ( var i = 1; i < 5; i++ )
						palette[i + 1] = (byte)(((5 - i) * palette[0] + i * palette[1]) / 5);
					palette[6] = 0;
					palette[7] = 255;
				}

				ulong bits = 0;
				for ( var i = 0; i < 6; i++ ) bits |= (ulong)block[2 + i] << (8 * i);
				for ( var i = 0; i < 16; i++ ) alphas[i] = palette[(int)((bits >> (3 * i)) & 7)];

				colorBlock = block[8..];
			}

			var c0 = (ushort)(colorBlock[0] | (colorBlock[1] << 8));
			var c1 = (ushort)(colorBlock[2] | (colorBlock[3] << 8));
			Unpack565( c0, colors[..4] );
			Unpack565( c1, colors[4..8] );

			if ( c0 > c1 || encoding != TxdEncoding.Dxt1 )
			{
				for ( var k = 0; k < 3; k++ )
				{
					colors[8 + k] = (byte)((2 * colors[k] + colors[4 + k]) / 3);
					colors[12 + k] = (byte)((colors[k] + 2 * colors[4 + k]) / 3);
				}
				colors[11] = colors[15] = 255;
			}
			else
			{
				for ( var k = 0; k < 3; k++ )
					colors[8 + k] = (byte)((colors[k] + colors[4 + k]) / 2);
				colors[11] = 255;
				colors[12] = colors[13] = colors[14] = colors[15] = 0; // 1-bit transparent
			}

			var indices = (uint)(colorBlock[4] | (colorBlock[5] << 8) | (colorBlock[6] << 16) | (colorBlock[7] << 24));

			for ( var py = 0; py < 4; py++ )
			for ( var px = 0; px < 4; px++ )
			{
				var x = bx * 4 + px;
				var y = by * 4 + py;
				if ( x >= width || y >= height ) continue;

				var i = py * 4 + px;
				var ci = (int)((indices >> (2 * i)) & 3);
				var o = (y * width + x) * 4;

				dst[o] = colors[ci * 4];
				dst[o + 1] = colors[ci * 4 + 1];
				dst[o + 2] = colors[ci * 4 + 2];
				dst[o + 3] = (byte)(colors[ci * 4 + 3] * alphas[i] / 255);
			}
		}
	}

	static void Unpack565( ushort c, Span<byte> rgba )
	{
		var r = (c >> 11) & 31;
		var g = (c >> 5) & 63;
		var b = c & 31;
		rgba[0] = (byte)((r << 3) | (r >> 2));
		rgba[1] = (byte)((g << 2) | (g >> 4));
		rgba[2] = (byte)((b << 3) | (b >> 2));
		rgba[3] = 255;
	}
}
