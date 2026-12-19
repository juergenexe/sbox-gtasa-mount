namespace GtaSa;

/// <summary>
/// A ped's ragdoll and hitboxes, built on its skeleton. GTA has neither (it animates deaths and tests hits against the
/// collision model), so they are made here from the bone positions: a body per limb part joined at the joints, and a
/// flesh hitbox on each part, with the head tagged for headshots.
/// </summary>
internal static class PedPhysics
{
	/// <summary>A limb part: the bone it rides on, the two points its capsule runs between, its thickness and mass.</summary>
	record Part( string Bone, string From, string To, float Radius, float Mass, string Parent, float Swing, bool Head = false );

	static readonly Part[] Parts =
	[
		new( "pelvis", "l_thigh", "r_thigh", 7.5f, 15, null, 0 ),
		new( "spine_upper", "spine", "neck", 7.5f, 20, "pelvis", 30 ),
		new( "head", "spine_upper", "head", 5f, 5, "spine_upper", 40, Head: true ),
		new( "l_upperarm", "l_upperarm", "l_forearm", 2.8f, 3, "spine_upper", 80 ),
		new( "l_forearm", "l_forearm", "l_hand", 2.5f, 2, "l_upperarm", 70 ),
		new( "r_upperarm", "r_upperarm", "r_forearm", 2.8f, 3, "spine_upper", 80 ),
		new( "r_forearm", "r_forearm", "r_hand", 2.5f, 2, "r_upperarm", 70 ),
		new( "l_thigh", "l_thigh", "l_calf", 4.5f, 9, "pelvis", 60 ),
		new( "l_calf", "l_calf", "l_foot", 3.5f, 5, "l_thigh", 70 ),
		new( "r_thigh", "r_thigh", "r_calf", 4.5f, 9, "pelvis", 60 ),
		new( "r_calf", "r_calf", "r_foot", 3.5f, 5, "r_thigh", 70 ),
	];

	/// <summary>Bones above the hips that carry skin. They sit at the hips in every pose.</summary>
	static readonly string[] AboveHips = ["root", "pelvis_root"];

	/// <summary>
	/// Skin weights moved from the bones above the hips onto the pelvis. A ragdoll leaves the bones above its root body
	/// where the ped stood, so any skin on them would stretch up into the air when the ped dies.
	/// </summary>
	public static Color32 RemapSkin( PedRig rig, Color32 indices )
	{
		var pelvis = rig.Bones.FindIndex( b => b.Name == "pelvis" );
		if ( pelvis < 0 ) return indices;

		byte Map( byte i ) => i < rig.Bones.Count && AboveHips.Contains( rig.Bones[i].Name ) ? (byte)pelvis : i;
		return new Color32( Map( indices.r ), Map( indices.g ), Map( indices.b ), Map( indices.a ) );
	}

	public static void Add( ModelBuilder builder, PedRig rig )
	{
		var bind = rig.Bones.ToDictionary( b => b.Name, b => GtaConvert.Transform( b.WorldPosition, b.WorldRotation ), StringComparer.OrdinalIgnoreCase );
		if ( Parts.Any( p => !bind.ContainsKey( p.Bone ) || !bind.ContainsKey( p.From ) || !bind.ContainsKey( p.To ) ) ) return;

		var flesh = Surface.FindByName( "flesh" );
		var hitboxes = builder.AddHitboxSet( "default" );
		var bodies = new Dictionary<string, int>();

		foreach ( var part in Parts )
		{
			var frame = bind[part.Bone];
			var a = frame.PointToLocal( bind[part.From].Position );
			var b = frame.PointToLocal( bind[part.To].Position );

			if ( part.Head )
			{
				// The head bone sits at the base of the skull: the capsule runs from just above it, along the spine, to the crown.
				var up = (b - a).Normal;
				a = b + up * 2;
				b = b + up * 8;
			}
			else if ( part.Bone == "spine_upper" )
			{
				b -= (b - a).Normal * 4; // stop below the chin, leaving the head to its own hitbox
			}
			else if ( part.Bone.EndsWith( "forearm" ) )
			{
				b += (b - a) * 0.35f; // cover the hand
			}

			var capsule = new Capsule( a, b, part.Radius );

			var body = builder.AddBody( part.Mass, flesh, part.Bone );
			body.SetBindPose( frame );
			body.AddCapsule( capsule );
			if ( part.Bone.EndsWith( "calf" ) )
			{
				// The foot rides on the calf.
				var side = part.Bone[0];
				var foot = frame.PointToLocal( bind[$"{side}_foot"].Position );
				var toe = bind.TryGetValue( $"{side}_toe", out var t ) ? frame.PointToLocal( t.Position ) : foot;
				body.AddCapsule( new Capsule( foot, toe, 3f ) );
			}
			bodies[part.Bone] = bodies.Count;

			var hitbox = hitboxes.AddCapsule( part.Bone, part.Bone, capsule ).WithSurface( "flesh" );
			if ( part.Head ) hitbox.AddTag( "head" );

			if ( part.Parent is null ) continue;

			// Joined where this part's bone starts, which is a point fixed in both bodies.
			var parentFrame = bind[part.Parent];
			var joint = builder.AddBallJoint( bodies[part.Parent], bodies[part.Bone], parentFrame.ToLocal( frame ), Transform.Zero, false );
			joint.EnableSwingLimit = true;
			joint.SwingLimit = part.Swing;
			joint.EnableTwistLimit = true;
			joint.TwistLimit = new Vector2( -25, 25 );
		}
	}
}
