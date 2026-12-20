using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// vehicles/&lt;car&gt;/rigged: the car as Sandbox's four wheel vehicle expects it. The body is skinned to a root bone
/// and a wheel sits on each corner's wheel_{c} / wheel_{c}_steer / wheel_{c}_spin bones, placed on the dff's wheel
/// dummies and sized from vehicles.ide's wheel scales.
/// </summary>
internal sealed class RiggedVehicleLoader( ContentRef source, IdeFile.ModelDef def, ContentRef wheelSource, IdeFile.ModelDef wheelDef ) : ResourceLoader<GtaSaMount>
{
	internal static readonly (string Corner, string Dummy, bool Front, bool Left)[] Corners =
	[
		("fl", "wheel_lf_dummy", true, true),
		("fr", "wheel_rf_dummy", true, false),
		("rl", "wheel_lb_dummy", false, true),
		("rr", "wheel_rb_dummy", false, false),
	];

	internal static Vector3? Dummy( DffFile dff, string name )
	{
		var frame = dff.Frames.FirstOrDefault( f => string.Equals( f.Name, name, StringComparison.OrdinalIgnoreCase ) );
		return frame is null ? null : GtaConvert.Position( frame.World.Pos );
	}

	internal static float WheelRadius( IdeFile.ModelDef def, bool front )
	{
		var scale = front ? def.WheelScaleFront : def.WheelScaleRear;
		return (scale > 0 ? scale : 0.7f) * GtaConvert.Scale / 2;
	}

	protected override object Load()
	{
		DffFile dff, wheelDff;
		try
		{
			dff = DffFile.Parse( Host.Read( source ) );
			wheelDff = wheelSource == source ? dff : DffFile.Parse( Host.Read( wheelSource ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] {Path}: {e.Message}" );
			return null;
		}

		var corners = Corners.Select( c => Dummy( dff, c.Dummy ) ).ToArray();
		if ( corners.Any( c => c is null ) ) return null;

		// Panels with a damaged version (bonnet, boot, doors, bumpers, windscreen) get a bone each for the intact and the
		// damaged mesh, so the car can swap them as it takes damage. The rest of the body rides on the root.
		var panels = ModelGeometry.Panels( dff );
		var panelFrames = new HashSet<string>( panels.Keys.SelectMany( p => new[] { $"{p}_ok", $"{p}_dam" } ), StringComparer.OrdinalIgnoreCase );
		var body = ModelGeometry.Build( Host, dff, def.Txd, def, VehiclePart.Body, panelFrames );
		var wheel = ModelGeometry.Build( Host, wheelDff, wheelDef.Txd, wheelDef, VehiclePart.Wheel );
		if ( body.Pieces.Count == 0 ) return null;

		var builder = Model.Builder.WithName( Path );

		// Bones in skinning order: root, then each corner's knuckle, steer (front only) and spin.
		var bones = new List<(string Name, Vector3 Position, string Parent)> { ("root", Vector3.Zero, null) };
		var spinBone = new int[4];
		for ( var i = 0; i < 4; i++ )
		{
			var (corner, _, front, _) = Corners[i];
			var at = corners[i].Value;
			bones.Add( ($"wheel_{corner}", at, "root") );
			var parent = $"wheel_{corner}";
			if ( front )
			{
				bones.Add( ($"wheel_{corner}_steer", at, parent) );
				parent = $"wheel_{corner}_steer";
			}
			spinBone[i] = bones.Count;
			bones.Add( ($"wheel_{corner}_spin", at, parent) );
		}
		// Each panel is a body group: intact, the game's damaged version, or gone (fallen off).
		var panelBones = new List<(int Bone, ModelGeometry Geometry, string Group, int Choice)>();
		foreach ( var (panel, (ok, damaged)) in panels )
		{
			var at = GtaConvert.Position( dff.Frames[ok.Frame].World.Pos );
			var group = $"{GtaCarDamage.PanelPrefix}{panel}";
			var choice = 0;
			foreach ( var (suffix, atomic) in new[] { ("", ok), (GtaCarDamage.DamagedSuffix, damaged) } )
			{
				panelBones.Add( (bones.Count, ModelGeometry.FromAtomics( Host, dff, [atomic], def.Txd, def ), group, choice++) );
				bones.Add( ($"{group}{suffix}", at, "root") );
			}
		}

		foreach ( var (name, position, parent) in bones )
			builder.AddBone( name, position, Rotation.Identity, parent );

		Material anyMaterial = null;
		foreach ( var (bone, geometry, group, choice) in panelBones )
			foreach ( var piece in geometry.Pieces )
			{
				anyMaterial ??= piece.Material;
				AddMesh( builder, piece, piece.Positions.Select( GtaConvert.Position ).ToArray(), piece.Normals.Select( GtaConvert.Direction ).ToArray(), bone, group, choice );
			}

		var bodyPoints = new List<Vector3>();
		foreach ( var piece in body.Pieces )
		{
			anyMaterial ??= piece.Material;
			var positions = piece.Positions.Select( GtaConvert.Position ).ToArray();
			bodyPoints.AddRange( positions );
			AddMesh( builder, piece, positions, piece.Normals.Select( GtaConvert.Direction ).ToArray(), 0, BodyGroup, 0 );
		}


		if ( wheel.Pieces.Count > 0 )
		{
			var wheelBounds = BBox.FromPoints( wheel.Pieces.SelectMany( p => p.Positions ).Select( GtaConvert.Position ) );
			var height = MathF.Max( wheelBounds.Size.z, 1 );
			var centre = wheelBounds.Center;

			for ( var i = 0; i < 4; i++ )
			{
				var (_, _, front, left) = Corners[i];
				var scale = WheelRadius( def, front ) * 2 / height;
				// The game turns the left side's wheels around so the rim faces out.
				var turn = left ? Rotation.FromYaw( 180 ) : Rotation.Identity;
				var at = corners[i].Value;
				var radius = WheelRadius( def, front );

				// Whole, then burst: down on its rim, smaller and off-centre, so it wobbles round as it turns.
				foreach ( var (choice, squash, drop) in new[] { (0, 1f, 0f), (1, 0.82f, 0.18f) } )
					foreach ( var piece in wheel.Pieces )
					{
						var positions = piece.Positions.Select( p =>
						{
							var local = turn * ((GtaConvert.Position( p ) - centre) * scale);
							return at + new Vector3( local.x * squash, local.y, local.z * squash - radius * drop );
						} ).ToArray();
						var normals = piece.Normals.Select( n => turn * GtaConvert.Direction( n ) ).ToArray();
						AddMesh( builder, piece, positions, normals, spinBone[i], TyreGroup( i ), choice );
					}
			}
		}

		// The "nothing" choices, after every real one (a group's choices go in the order they're added): a panel
		// knocked off, or the body and wheels hidden on a piece that fell off.
		foreach ( var group in panelBones.Select( p => p.Group ).Distinct().Append( BodyGroup ) )
			AddNothing( builder, anyMaterial, group, group == BodyGroup ? 1 : 2 );
		if ( wheel.Pieces.Count > 0 )
			for ( var i = 0; i < 4; i++ ) AddNothing( builder, anyMaterial, TyreGroup( i ), 2 );

		GtaModelLoader.AddHulls( builder, bodyPoints );
		return builder.Create();
	}

	internal const string BodyGroup = "body";

	/// <summary>Each wheel's body group: 0 whole, 1 burst, 2 nothing (on a part that fell off).</summary>
	internal static string TyreGroup( int corner ) => $"tyre_{Corners[corner].Corner}";

	/// <summary>An empty choice for a body group: one triangle with no area.</summary>
	static void AddNothing( ModelBuilder builder, Material material, string group, int choice )
	{
		if ( material is null ) return;
		var verts = new GtaSkinnedVertex[3];
		for ( var i = 0; i < 3; i++ ) verts[i] = new GtaSkinnedVertex { Normal = Vector3.Up, Tangent = ModelGeometry.TangentFor( Vector3.Up ), BlendWeights = new Color32( 255, 0, 0, 0 ) };
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer( 3, verts );
		mesh.CreateIndexBuffer( 3, new List<int> { 0, 1, 2 } );
		mesh.Bounds = new BBox( -1, 1 );
		builder.AddMesh( mesh, group, choice );
	}

	static void AddMesh( ModelBuilder builder, ModelGeometry.Piece piece, Vector3[] positions, Vector3[] normals, int bone, string group, int choice )
	{
		var verts = new GtaSkinnedVertex[positions.Length];
		var index = new Color32( (byte)bone, 0, 0, 0 );
		var weight = new Color32( 255, 0, 0, 0 );
		for ( var i = 0; i < verts.Length; i++ )
		{
			verts[i] = new GtaSkinnedVertex
			{
				Position = positions[i],
				Normal = normals[i],
				Tangent = ModelGeometry.TangentFor( normals[i] ),
				TexCoord = piece.UVs[i],
				Color = piece.Colors[i],
				BlendIndices = index,
				BlendWeights = weight,
			};
		}

		var mesh = new Mesh( piece.Material );
		mesh.CreateVertexBuffer( verts.Length, verts );
		mesh.CreateIndexBuffer( piece.Indices.Count, piece.Indices );
		mesh.Bounds = BBox.FromPoints( positions );
		builder.AddMesh( mesh, group, choice );
	}
}
