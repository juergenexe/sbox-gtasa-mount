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
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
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
float g_flGtaRoughness < Default( 0.85 ); >;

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

	float3 baked = lerp( float3( 1, 1, 1 ), i.vVertexColor.rgb, g_flGtaPrelight );

	m.Albedo = texel.rgb * g_vGtaTint.rgb * baked;
	m.Normal = normalize( i.vNormalWs );
	m.TextureCoords = i.vTextureCoords.xy;
	m.Roughness = g_flGtaRoughness;
	m.Metalness = 0;
	m.AmbientOcclusion = 1;
	m.TintMask = 1;
	m.Opacity = alpha;
	m.Emission = 0;
	m.Transmission = 0;

	return ShadingModelStandard::Shade( i, m );
}
#endif
