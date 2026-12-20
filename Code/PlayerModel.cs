using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// peds/cj.vmdl: the player put together the way the game does it, from the body parts and clothes in
/// models/player.img. Each part is a separate skinned model on the same skeleton; clothes with see-through
/// bits (the vest) are laid over the skin texture of that body part, the rest replace it.
/// </summary>
internal sealed class PlayerModelLoader( IReadOnlyList<PlayerModelLoader.Part> outfit ) : ResourceLoader<GtaSaMount>
{
	/// <summary>One body part: its model, the clothing texture on it, and the skin under it (if any).</summary>
	internal sealed record Part( string Model, string Txd, string Texture, string SkinTxd = null, string SkinTexture = null );

	/// <summary>What the player wears when the game starts: white vest, blue jeans, black sneakers.</summary>
	internal static readonly Part[] StartingClothes =
	[
		new( "head", "player_face", "face" ),
		new( "vest", "vest", "vest", "player_torso", "torso" ),
		new( "hands", "vest", "vest", "player_torso", "torso" ), // the hands are painted on the torso texture
		new( "jeans", "jeansdenim", "legs" ),
		new( "sneaker", "sneakerbincblk", "sneakerbincblk" ),
	];

	/// <summary>The model the player's skeleton, animations and collision come from.</summary>
	internal const string SkeletonModel = "vest";

	protected override object Load()
	{
		var builder = Model.Builder.WithName( Path );
		var points = new List<Vector3>();
		var indices = new List<int>();
		PedRig rig = null;

		foreach ( var part in outfit )
		{
			if ( Host.FindContent( $"{part.Model}.dff" ) is not { } source ) continue;

			DffFile dff;
			try { dff = DffFile.Parse( Host.Read( source ) ); }
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] {part.Model}: {e.Message}" );
				continue;
			}

			RigidShoulders( dff );
			var geometry = ModelGeometry.Build( Host, dff, part.Txd, null );
			if ( geometry.Rig is null || geometry.Pieces.Count == 0 ) continue;
			rig ??= geometry.Rig;

			var material = Material( part );
			foreach ( var piece in geometry.Pieces )
				piece.Material = material ?? piece.Material;

			// Every part is skinned to the same 32-bone skeleton, so their bone indices already agree.
			GtaModelLoader.AddMeshes( builder, geometry.Pieces, rig, points, indices );
		}

		if ( rig is null ) return null;

		GtaModelLoader.AddBones( builder, rig );
		PedPhysics.Add( builder, rig );
		return builder.Create();
	}

	/// <summary>
	/// The player's skeleton has a shoulder muscle bone on each upper arm (ids 301/302, which are the chest on other
	/// peds). The game bulks them up with CJ's muscle stat; left to the animations they pull the shoulders into
	/// points. Skin their vertices to the upper arm itself, which is where the game's default build has them.
	/// </summary>
	static void RigidShoulders( DffFile dff )
	{
		var order = dff.SkinBoneFrames();
		if ( order.Count == 0 ) return;
		int Index( int id ) => order.FindIndex( f => dff.Frames[f].BoneId == id );

		var remap = new Dictionary<byte, byte>();
		foreach ( var (muscle, arm) in new[] { (301, 22), (302, 32) } )
		{
			var from = Index( muscle );
			var to = Index( arm );
			if ( from < 0 || to < 0 ) continue;
			var parent = dff.Frames[order[from]].Parent;
			if ( parent != order[to] ) continue; // a ped whose 301/302 really is the chest
			remap[(byte)from] = (byte)to;
		}
		if ( remap.Count == 0 ) return;

		foreach ( var g in dff.Geometries )
			if ( g.SkinIndices is { } indices )
				for ( var i = 0; i < indices.Length; i++ )
					if ( remap.TryGetValue( indices[i], out var to ) ) indices[i] = to;
	}

	Material Material( Part part )
	{
		var cloth = Host.GetTxd( part.Txd )?.Find( part.Texture );
		if ( cloth is null ) return null;

		var key = $"__player/{part.Txd}/{part.Texture}/{part.SkinTxd}/{part.SkinTexture}";
		return Host.GetMaterial( key, () =>
		{
			var rgba = cloth.DecodeRgba();
			var skin = part.SkinTxd is null ? null : Host.GetTxd( part.SkinTxd )?.Find( part.SkinTexture );
			if ( skin is not null ) rgba = Over( rgba, cloth.Width, cloth.Height, skin.DecodeRgba(), skin.Width, skin.Height );

			var texture = Texture.Create( cloth.Width, cloth.Height ).WithData( rgba ).WithMips().Finish();
			var material = Sandbox.Material.Create( $"gtasa/materials/player/{part.Model}_{part.Texture}.vmat", "shaders/gtasa.shader" );
			if ( material is null ) return null;

			material.Set( "Color", texture );
			material.Set( "g_vGtaTint", Vector4.One );
			material.Set( "g_flGtaRoughness", 0.85f );
			material.Set( "g_flGtaPrelight", 0f );
			return material;
		} );
	}

	/// <summary>The clothing laid over the skin by its alpha, at the clothing's size.</summary>
	static byte[] Over( byte[] top, int w, int h, byte[] under, int uw, int uh )
	{
		var result = new byte[w * h * 4];
		for ( var y = 0; y < h; y++ )
		for ( var x = 0; x < w; x++ )
		{
			var i = (y * w + x) * 4;
			var j = ((y * uh / h) * uw + x * uw / w) * 4;
			var a = top[i + 3] / 255f;
			for ( var c = 0; c < 3; c++ )
				result[i + c] = (byte)(top[i + c] * a + under[j + c] * (1 - a));
			result[i + 3] = 255;
		}
		return result;
	}
}
