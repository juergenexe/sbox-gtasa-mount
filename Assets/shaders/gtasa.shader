// GTA San Andreas mount: one texture, RenderWare material colour, optional baked vertex light.

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
#include "sbox/common_features.slangh"

Feature( F_TRANSLUCENT, 0..1, "Translucent" );

#include "sbox/shared.slangh"

#define CUSTOM_MATERIAL_INPUTS

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
	// The mesh's own baked light (the engine's vertex colour is the instance tint), by day and at night.
	float4 vGtaDay : COLOR0 < Semantic( None ); >;
	float4 vGtaNight : TEXCOORD5 < Semantic( None ); >;
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
	float4 vGtaDay : TEXCOORD8;
	float4 vGtaNight : TEXCOORD9;
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	i.vGtaDay = v.vGtaDay;
	i.vGtaNight = v.vGtaNight;
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
#include "sbox/pixel.slangh"

SamplerState g_sGtaSampler < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;
CreateInputTexture2D( Color, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.00, 1.00, 1.00, 1.00 ) );
Texture2D g_tColor < Channel( RGBA, Box( Color ), Srgb ); OutputFormat( DXT5 ); SrgbRead( true ); >;

// RenderWare material colour (vehicle paint, tinted glass, ...).
float4 g_vGtaTint < Default4( 1.0, 1.0, 1.0, 1.0 ); >;
// How much of the baked per-vertex light (prelit colours on map objects) to keep, 0..1.
float g_flGtaPrelight < Default( 0.0 ); >;
// A car's lamps: 1 head, 2 tail. The car sets how bright each pair is on its renderer.
float g_flGtaLamp < Default( 0.0 ); >;
float g_flGtaHeadLamps < Attribute( "GtaHeadLamps" ); Default( 0.0 ); >;
float g_flGtaTailLamps < Attribute( "GtaTailLamps" ); Default( 0.0 ); >;
float g_flGtaRoughness < Default( 0.85 ); >;
// 0 by day, 1 at night: set on the scene by the time cycle. Map objects glow with their night light.
float g_flGtaNight < Attribute( "GtaNight" ); Default( 0.0 ); >;
// How bright that night light is.
float g_flGtaNightGlow < Attribute( "GtaNightGlow" ); Default( 3.0 ); >;

StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) )

#if S_TRANSLUCENT
	BoolAttribute( translucent, true );
	RenderState( BlendEnable, true );
	RenderState( SrcBlend, SRC_ALPHA );
	RenderState( DstBlend, INV_SRC_ALPHA );
	RenderState( DepthWriteEnable, false );
#endif

// Run the pixel shader in depth and shadow passes too, so cut-out fences and leaves clip there.
BoolAttribute( alphatest, true );

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	Material m = Material::From( i );

	float4 texel = Tex2DS( g_tColor, g_sGtaSampler, i.vTextureCoords.xy );
	float alpha = texel.a * g_vGtaTint.a;

	#if !S_TRANSLUCENT
		clip( alpha - 0.5 );
	#endif

	float3 baked = lerp( float3( 1, 1, 1 ), i.vGtaDay.rgb, g_flGtaPrelight );

	m.Albedo = texel.rgb * g_vGtaTint.rgb * baked;
	m.Normal = normalize( i.vNormalWs );
	m.TextureCoords = i.vTextureCoords.xy;
	m.Roughness = g_flGtaRoughness;
	m.Metalness = 0;
	m.AmbientOcclusion = 1;
	m.TintMask = 1;
	m.Opacity = alpha;
	// After dark the game lights the map with its night prelight (lit windows, street lamps' pools); the sun and
	// sky no longer do. Only map objects have it (prelight on).
	float glow = g_flGtaNight * g_flGtaNightGlow * step( 0.01, g_flGtaPrelight );
	m.Emission = texel.rgb * g_vGtaTint.rgb * SrgbGammaToLinear( i.vGtaNight.rgb ) * glow;
	float lamp = g_flGtaHeadLamps * step( 0.5, g_flGtaLamp ) * step( g_flGtaLamp, 1.5 ) + g_flGtaTailLamps * step( 1.5, g_flGtaLamp );
	m.Emission += texel.rgb * g_vGtaTint.rgb * lamp;
	m.Transmission = 0;

	return ShadingModelStandard::Shade( i, m );
}
#endif
