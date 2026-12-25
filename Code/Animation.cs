using GtaSa.Formats;
using Sandbox.Animation;

namespace GtaSa;

/// <summary>
/// A ped's skeleton from its .dff: the HAnim bones in skinning order with bind transforms.
/// Bones are named from their HAnim id, so every ped (and every animation) agrees on the names.
/// </summary>
internal sealed class PedRig
{
	public sealed record Bone( string Name, int Id, int Parent, RwQuat LocalRotation, RwVec3 LocalPosition, RwQuat WorldRotation, RwVec3 WorldPosition );

	public List<Bone> Bones { get; } = new();

	public int IndexOfId( int id ) => Bones.FindIndex( b => b.Id == id );

	/// <summary>San Andreas ped bone ids.</summary>
	static readonly Dictionary<int, string> Names = new()
	{
		[0] = "root", [1] = "pelvis_root", [2] = "pelvis", [3] = "spine", [4] = "spine_upper", [5] = "neck",
		[6] = "head_upper", [7] = "head_brow", [8] = "head",
		[21] = "r_clavicle", [22] = "r_upperarm", [23] = "r_forearm", [24] = "r_hand", [25] = "r_fingers", [26] = "r_finger01",
		[31] = "l_clavicle", [32] = "l_upperarm", [33] = "l_forearm", [34] = "l_hand", [35] = "l_fingers", [36] = "l_finger01",
		[41] = "l_thigh", [42] = "l_calf", [43] = "l_foot", [44] = "l_toe",
		[51] = "r_thigh", [52] = "r_calf", [53] = "r_foot", [54] = "r_toe",
		[201] = "belly", [301] = "r_breast", [302] = "l_breast",
	};

	public static PedRig From( DffFile dff )
	{
		var frames = dff.SkinBoneFrames();
		if ( frames.Count == 0 ) return null;

		var rig = new PedRig();
		var used = new HashSet<string>();

		for ( var i = 0; i < frames.Count; i++ )
		{
			var frame = dff.Frames[frames[i]];

			// Parent bone: walk up the frame tree to the nearest frame that is also a bone.
			var parent = -1;
			for ( var p = frame.Parent; p >= 0 && p < dff.Frames.Count; p = dff.Frames[p].Parent )
			{
				parent = frames.IndexOf( p );
				if ( parent >= 0 ) break;
			}

			var worldRot = RwQuat.FromMatrix( frame.World );
			var worldPos = frame.World.Pos;
			RwQuat localRot;
			RwVec3 localPos;
			if ( parent >= 0 )
			{
				var pb = rig.Bones[parent];
				var inv = pb.WorldRotation.Conjugate;
				localRot = (inv * worldRot).Normalized();
				localPos = inv.Rotate( worldPos - pb.WorldPosition );
			}
			else
			{
				localRot = worldRot;
				localPos = worldPos;
			}

			var name = Names.TryGetValue( frame.BoneId, out var known ) ? known : $"bone_{frame.BoneId}";
			if ( !used.Add( name ) ) name = $"{name}_{i}";

			rig.Bones.Add( new Bone( name, frame.BoneId, parent, localRot, localPos, worldRot, worldPos ) );
		}

		return rig;
	}
}

/// <summary>Turns one .ifp animation into local bone transforms for a rig.</summary>
internal static class AnimSampler
{
	public const float FrameRate = 30f;

	/// <summary>Horizontal root speed of an animation in inches per second (walk and run cycles move forward).</summary>
	public static float GroundSpeed( IfpAnimation anim )
	{
		var root = anim.Tracks.FirstOrDefault( t => t.HasTranslation );
		var duration = anim.Duration;
		if ( root is null || duration <= 0 ) return 0;

		var a = root.Keys[0].Translation.Value;
		var b = root.Keys[^1].Translation.Value;
		var d = new RwVec3( b.X - a.X, b.Y - a.Y, 0 );
		return d.Length / duration * GtaConvert.Scale;
	}

	/// <summary>
	/// Sample every frame. The file's rotation convention is checked against the bind pose and flipped if needed,
	/// and forward drift of the root is removed so walk cycles stay in place (the NPC moves itself).
	/// </summary>
	public static List<Transform[]> Sample( PedRig rig, IfpAnimation anim, bool keepDrift = false )
	{
		var tracks = new IfpTrack[rig.Bones.Count];
		foreach ( var track in anim.Tracks )
		{
			var index = track.BoneId >= 0 ? rig.IndexOfId( track.BoneId ) : -1;
			if ( index < 0 ) index = rig.Bones.FindIndex( b => b.Name.Equals( track.Name, StringComparison.OrdinalIgnoreCase ) );
			if ( index < 0 ) continue;

			// The player's 301/302 sit on the upper arms as shoulder muscles; on every other ped they're on the
			// chest, and the animations' tracks for them are made for that. Played on the player they'd pull the
			// shoulders out of shape, so the player's stay where the arm carries them.
			var bone = rig.Bones[index];
			if ( bone.Id is 301 or 302 && bone.Parent >= 0 && rig.Bones[bone.Parent].Id is 22 or 32 or 23 or 33 ) continue;

			tracks[index] ??= track;
		}

		var conjugate = UsesConjugate( rig, tracks );

		var rootIndex = Array.FindIndex( tracks, t => t is not null && t.HasTranslation );
		var duration = anim.Duration;
		RwVec3 driftTotal = default;
		if ( rootIndex >= 0 && duration > 0 && !keepDrift )
		{
			var first = tracks[rootIndex].Keys[0].Translation.Value;
			var last = tracks[rootIndex].Keys[^1].Translation.Value;
			driftTotal = new RwVec3( last.X - first.X, last.Y - first.Y, 0 );
		}

		var count = Math.Max( 2, (int)MathF.Ceiling( duration * FrameRate ) + 1 );
		var frames = new List<Transform[]>( count );

		for ( var f = 0; f < count; f++ )
		{
			var time = MathF.Min( f / FrameRate, duration );
			var locals = new Transform[rig.Bones.Count];

			for ( var b = 0; b < rig.Bones.Count; b++ )
			{
				var bone = rig.Bones[b];
				var rotation = bone.LocalRotation;
				var position = bone.LocalPosition;

				if ( tracks[b] is { } track )
				{
					var (r, t) = track.Sample( time );
					rotation = (conjugate ? r.Conjugate : r).Normalized();
					if ( t is { } tp )
					{
						position = tp;
						if ( b == rootIndex && duration > 0 )
							position -= driftTotal * (time / duration);
					}
				}

				locals[b] = GtaConvert.Transform( position, rotation );
			}

			frames.Add( locals );
		}

		return frames;
	}

	/// <summary>
	/// Whether this file's quaternions are the inverse of what our matrix maths produces. Most bones of any
	/// animation sit close to the bind pose on the first frame, so whichever reading is closer wins.
	/// </summary>
	static bool UsesConjugate( PedRig rig, IfpTrack[] tracks )
	{
		float direct = 0, inverse = 0;
		for ( var b = 0; b < tracks.Length; b++ )
		{
			if ( tracks[b] is not { Keys.Length: > 0 } track ) continue;
			var q = track.Keys[0].Rotation;
			var bind = rig.Bones[b].LocalRotation;
			direct += RwQuat.Angle( bind, q );
			inverse += RwQuat.Angle( bind, q.Conjugate );
		}
		return inverse < direct;
	}
}

/// <summary>A ped's bind skeleton as an s&amp;box skeleton resource.</summary>
internal sealed class PedSkeletonLoader( string model ) : ResourceLoader<GtaSaMount>
{
	protected override object Load()
	{
		var rig = Host.GetRig( model );
		if ( rig is null ) return null;

		var builder = Skeleton.Builder;
		foreach ( var bone in rig.Bones )
			builder.AddBone( bone.Name, GtaConvert.Transform( bone.LocalPosition, bone.LocalRotation ), bone.Parent < 0 ? null : rig.Bones[bone.Parent].Name );

		// The upper body (chest up, arms, head), for aiming, shooting and reloading over whatever the legs do.
		var upper = new Dictionary<string, float>();
		for ( var i = 0; i < rig.Bones.Count; i++ )
		{
			for ( var b = i; b >= 0; b = rig.Bones[b].Parent )
			{
				if ( rig.Bones[b].Name == "spine_upper" ) { upper[rig.Bones[i].Name] = 1; break; }
				if ( rig.Bones[b].Name == "spine" && b == i ) { upper[rig.Bones[i].Name] = 0.5f; break; }
			}
		}
		builder.AddBoneMask( PedGraphLoader.UpperBody, upper, 0 );

		return builder.Create( Path );
	}
}

/// <summary>One .ifp animation sampled onto a ped's skeleton.</summary>
internal sealed class PedClipLoader( string model, string ifp, string anim, bool looping ) : ResourceLoader<GtaSaMount>
{
	protected override object Load()
	{
		var rig = Host.GetRig( model );
		var animation = Host.GetIfp( ifp )?.Find( anim );
		if ( rig is null || animation is null ) return null;

		var skeleton = Skeleton.Load( GtaSaMount.ResourcePath( GtaSaMount.SkeletonPath( model ), ".skel" ) );
		if ( !skeleton.IsValid() ) return null;

		var builder = Clip.Builder;
		builder.FrameRate = AnimSampler.FrameRate;
		builder.Skeleton = skeleton;
		foreach ( var frame in AnimSampler.Sample( rig, animation, PedGraphLoader.KeepsRootMotion( anim ) ) )
			builder.AddFrame( frame );

		return builder.Create( Path );
	}
}

/// <summary>
/// The NPC animation graph for one ped: idle / walk / run / sprint blended by speed using the ped's own
/// walk style from animgrp.dat, plus a death animation.
/// </summary>
internal sealed class PedGraphLoader( string model, bool player = false ) : ResourceLoader<GtaSaMount>
{
	public const string UpperBody = "upper_body";

	/// <summary>The player's extra parameters: jumping and climbing, what's in hand, aiming, firing, reloading.</summary>
	public const string Jump = "jump", Climb = "climb", Climbing = "climbing", Hold = "hold", Gun = "gun", Aiming = "aiming", Firing = "firing", Reloading = "reloading", MoveX = "move_x", MoveY = "move_y";

	/// <summary>
	/// Aiming like the game's IK: a one-handed gun's arm reaches for <see cref="AimHand"/> (the game's arm aim),
	/// and the chest leans by <see cref="AimPitch"/> degrees (positive down) to aim up and down, weighted by <see cref="AimLean"/>.
	/// </summary>
	public const string ArmAim = "arm_aim", AimHand = "aim_hand", AimPitch = "aim_pitch", AimLean = "aim_lean";
	public static readonly string[] JumpStages = ["none", "launch", "glide", "land"];
	public static readonly string[] ClimbStages = ["none", "jump", "pull", "stand"];
	public static readonly string[] Holds = ["none", "onehand", "twohand"];

	/// <summary>Per weapon animation group (weapon.dat): its fire and reload clips.</summary>
	public static readonly Dictionary<string, ((string Ifp, string Anim) Fire, (string Ifp, string Anim)? Reload)> GunAnims = new()
	{
		["colt45"] = (("colt45", "colt45_fire"), ("colt45", "colt45_reload")),
		["python"] = (("python", "python_fire"), ("python", "python_reload")),
		["silenced"] = (("silenced", "Silence_fire"), ("silenced", "Silence_reload")),
		["shotgun"] = (("shotgun", "shotgun_fire"), null),
		["sawnoff"] = (("colt45", "colt45_fire"), ("colt45", "sawnoff_reload")),
		["buddy"] = (("buddy", "buddy_fire"), ("buddy", "buddy_reload")),
		["uzi"] = (("uzi", "UZI_fire"), ("uzi", "UZI_reload")),
		["rifle"] = (("rifle", "RIFLE_fire"), ("rifle", "RIFLE_load")),
		["sniper"] = (("sniper", "WEAPON_sniper"), null),
		["flame"] = (("flame", "FLAME_fire"), null),
		["grenade"] = (("grenade", "WEAPON_throw"), null),
		["rocket"] = (("rocket", "RocketFire"), null),
		["spraycan"] = (("spraycan", "spraycan_fire"), null),
		["fists"] = (("ped", "FightA_1"), null),
		["bat"] = (("baseball", "Bat_1"), null),
		["knife"] = (("knife", "knife_1"), null),
		["chainsaw"] = (("chainsaw", "CSAW_1"), null),
	};

	/// <summary>How the rider sits each kind of bike (vehicles.ide's anim group): sports bike, chopper, scooter, dirt bike, bicycles.</summary>
	public static readonly Dictionary<string, (string Ifp, string Anim)> RideAnims = new()
	{
		["bikes"] = ("bikes", "BIKEs_Ride"),
		["bikeh"] = ("bikeh", "BIKEh_Ride"),
		["bikev"] = ("bikev", "BIKEv_Ride"),
		["biked"] = ("biked", "BIKEd_Ride"),
		["bmx"] = ("bmx", "BMX_Ride"),
		["mtb"] = ("mtb", "MTB_Ride"),
		["choppa"] = ("choppa", "CHOPPA_ride"),
	};

	/// <summary>Sat in a car (or a boat, helicopter or plane), or astride one of the bikes above.</summary>
	public const string Ride = "ride";

	/// <summary>
	/// The rest of each bike style's clips: a foot down when stopped, leaning into turns, and getting on and off by
	/// the left side. The getting on and off clips start (or end) with the ped standing beside the bike: the
	/// <c>Door</c> offsets are where, from where it sits, in the seat's space (read off the clips' root motion).
	/// </summary>
	public sealed record BikeClips( (string Ifp, string Anim) Still, (string Ifp, string Anim) Left, (string Ifp, string Anim) Right,
		(string Ifp, string Anim) GetOn, float GetOnSeconds, Vector3 OnDoor, (string Ifp, string Anim) GetOff, float GetOffSeconds, Vector3 OffDoor );

	/// <summary>Clip root offset (metres, the game's ped space) to where the body stands, from the seat (inches).</summary>
	static Vector3 Door( float x, float y, float z ) => new Vector3( -y, x, -z ) * GtaConvert.Scale;

	// Which of each style's left and right hand clips ends up on the bike's left once converted differs from style
	// to style, so they're picked by their root motion: the ones that start (or end) beside its left side.
	static BikeClips Bike( string ifp, string prefix, string still, string on, float onSeconds, Vector3 onDoor, string off, float offSeconds, Vector3 offDoor ) => new(
		(ifp, prefix + still), (ifp, prefix + "Left"), (ifp, prefix + "Right"),
		(ifp, prefix + on), onSeconds, onDoor, (ifp, prefix + off), offSeconds, offDoor );

	public static readonly Dictionary<string, BikeClips> BikeAnims = new()
	{
		["bikes"] = Bike( "bikes", "BIKEs_", "Still", "jumponR", 0.9f, Door( 0.897f, -0.377f, -0.055f ), "getoffRHS", 1.1f, Door( 0.88f, -0.369f, -0.027f ) ),
		["bikeh"] = Bike( "bikeh", "BIKEh_", "Still", "jumponL", 1.467f, Door( 0.677f, 0.021f, -0.356f ), "getoffRHS", 0.733f, Door( 0.659f, 0f, -0.359f ) ),
		["bikev"] = Bike( "bikev", "BIKEv_", "Still", "jumponR", 0.667f, Door( 0.655f, -0.124f, -0.107f ), "getoffRHS", 0.667f, Door( 0.659f, -0.119f, -0.079f ) ),
		["biked"] = Bike( "biked", "BIKEd_", "Still", "jumponR", 0.967f, Door( 0.857f, -0.221f, 0.005f ), "getoffRHS", 1.0f, Door( 0.857f, -0.221f, 0.041f ) ),
		["bmx"] = Bike( "bmx", "BMX_", "still", "jumponL", 0.9f, Door( 0.855f, 0.107f, -0.07f ), "getoffLHS", 0.733f, Door( 0.85f, 0.109f, -0.062f ) ),
		["mtb"] = Bike( "mtb", "MTB_", "still", "jumponL", 0.8f, Door( 0.85f, -0.27f, 0.137f ), "getoffLHS", 0.733f, Door( 0.84f, -0.26f, 0.132f ) ),
		["choppa"] = Bike( "choppa", "CHOPPA_", "Still", "jumponL", 0.7f, Door( 0.855f, 0.107f, -0.041f ), "getoffLHS", 0.733f, Door( 0.85f, 0f, -0.041f ) ),
	};

	static IEnumerable<(string Ifp, string Anim)> BikeClipList => BikeAnims.Values.SelectMany( b => new[] { b.Still, b.Left, b.Right, b.GetOn, b.GetOff } );

	/// <summary>Astride a bike: how fast it's going (inches a second) and how hard it's steered (-1 right to 1 left).</summary>
	public const string RideSpeed = "ride_speed", RideLean = "ride_lean";

	public static readonly (string Ifp, string Anim)[] PlayerAnims =
	[
		("ped", "JUMP_launch"), ("ped", "JUMP_glide"), ("ped", "JUMP_land"),
		("ped", "CLIMB_jump"), ("ped", "CLIMB_Pull"), ("ped", "CLIMB_Stand"),
		("ped", "IDLE_armed"), ("ped", "WALK_armed"), ("ped", "run_armed"), ("ped", "run_1armed"),
		("ped", "Gun_stand"), ("ped", "GunMove_FWD"), ("ped", "GunMove_BWD"), ("ped", "GunMove_L"), ("ped", "GunMove_R"),
	];

	/// <summary>
	/// Getting in and out of a car by the driver's door, pulling a driver out, and being pulled out: the game's own
	/// clips. Each starts or ends with the ped standing at the door, which is <see cref="DoorFromSeat"/> from where
	/// it sits (in the seat's space: back a little, out to the left, up), so the body is placed there while one plays.
	/// </summary>
	public const string CarMove = "car_move", Jacked = "jacked";
	public static readonly string[] CarMoves = ["none", "getin", "getout", "pullout", "geton", "getoff"];
	public static readonly (string Ifp, string Anim) GetIn = ("ped", "CAR_getin_LHS"), GetOut = ("ped", "CAR_getout_LHS"),
		PullOut = ("ped", "CAR_pullout_LHS"), JackedAnim = ("ped", "CAR_jackedLHS");
	public const float GetInSeconds = 1.0f, GetOutSeconds = 1.13f, PullOutSeconds = 2.3f, JackedSeconds = 2.9f;
	public static readonly Vector3 DoorFromSeat = new( -19.3f, 37.4f, 13.8f );
	/// <summary>Where a jacked ped ends up lying, from the door (its clip carries it out onto the road).</summary>
	public static readonly Vector3 JackedLanding = new( -31.9f, 88.6f, 0 );
	public static readonly (string Ifp, string Anim)[] CarAnims = [GetIn, GetOut, PullOut, JackedAnim];

	/// <summary>Clips that play once and stop on their last frame.</summary>
	/// <summary>
	/// Clips played from a fixed spot that carry the body somewhere (into a seat, out onto the road, onto a bike):
	/// their root travels as in the game. Walk cycles and the rest have it taken out so they stay in place.
	/// </summary>
	public static bool KeepsRootMotion( string anim ) => CarAnims.Any( c => c.Anim == anim )
		|| BikeAnims.Values.Any( b => b.GetOn.Anim == anim || b.GetOff.Anim == anim );

	public static bool PlaysOnce( string anim ) => anim == DeathAnim || CarAnims.Any( c => c.Anim == anim )
		|| BikeAnims.Values.Any( b => b.GetOn.Anim == anim || b.GetOff.Anim == anim );

	public static IEnumerable<(string Ifp, string Anim)> AllPlayerAnims =>
		PlayerAnims.Concat( CarAnims ).Concat( SwimAnims ).Concat( RideAnims.Values ).Concat( BikeClipList ).Concat( GunAnims.Values.Select( g => g.Fire ) ).Concat( GunAnims.Values.Where( g => g.Reload is not null ).Select( g => g.Reload.Value ) ).Distinct();

	public const string Speed = "speed";
	public const string Dying = "dying";
	public const string Seated = "seated";
	public const string Falling = "falling";
	public const string FallAnim = "FALL_fall";
	public const string SitAnim = "CAR_sit";
	public const string DeathAnim = "KO_shot_front";
	public const float DeathSeconds = 1.6f;
	/// <summary>Where in a fire animation the arms are up and aimed, before the recoil.</summary>
	public const float AimTime = 0.12f;

	/// <summary>The player swims: treading water, breaststroke, front crawl, and under the surface.</summary>
	public const string Swimming = "swimming", Underwater = "underwater";
	public static readonly (string Ifp, string Anim) Tread = ("ped", "Swim_Tread"), Breast = ("swim", "Swim_Breast"), Crawl = ("swim", "SWIM_crawl"), Under = ("swim", "Swim_Under");
	public static readonly (string, string)[] SwimAnims = [Tread, Breast, Crawl, Under];

	protected override object Load()
	{
		var skeleton = Skeleton.Load( GtaSaMount.ResourcePath( GtaSaMount.SkeletonPath( model ), ".skel" ) );
		if ( !skeleton.IsValid() ) return null;

		var moves = Host.MovesFor( model );
		var builder = new GraphBuilder().WithSkeleton( skeleton );

		GraphBuilder.Node ClipNode( (string Ifp, string Anim) a, bool loop ) => builder.Clip(
			Clip.Load( GtaSaMount.ResourcePath( GtaSaMount.ClipPath( model, a.Ifp, a.Anim ), ".anim" ) ),
			new() { Looping = loop, SampleRootMotion = false } );

		var speed = builder.FloatParameter( Speed );
		var dying = builder.BoolParameter( Dying );
		var seated = builder.BoolParameter( Seated );
		var falling = builder.BoolParameter( Falling );
		var jacked = builder.BoolParameter( Jacked );
		// Every parameter goes in before the first node, or the builder refuses the whole graph (and CJ had none).
		var swimming = player ? builder.BoolParameter( Swimming ) : default;
		var underwater = player ? builder.BoolParameter( Underwater ) : default;
		var jump = player ? builder.IdParameter( Jump, JumpStages ) : default;
		var climb = player ? builder.IdParameter( Climb, ClimbStages ) : default;
		var hold = player ? builder.IdParameter( Hold, Holds ) : default;
		var gun = player ? builder.IdParameter( Gun, ["none", .. GunAnims.Keys] ) : default;
		var aiming = player ? builder.BoolParameter( Aiming ) : default;
		var firing = player ? builder.BoolParameter( Firing ) : default;
		var reloading = player ? builder.BoolParameter( Reloading ) : default;
		var moveX = player ? builder.FloatParameter( MoveX ) : default;
		var moveY = player ? builder.FloatParameter( MoveY ) : default;
		var climbing = player ? builder.BoolParameter( Climbing ) : default;
		var ride = player ? builder.IdParameter( Ride, ["car", .. RideAnims.Keys] ) : default;
		var rideSpeed = player ? builder.FloatParameter( RideSpeed ) : default;
		var rideLean = player ? builder.FloatParameter( RideLean ) : default;
		var armAim = player ? builder.BoolParameter( ArmAim ) : default;
		var carMove = player ? builder.IdParameter( CarMove, CarMoves ) : default;
		var aimHand = player ? builder.TargetParameter( AimHand ) : default;
		var aimPitch = player ? builder.FloatParameter( AimPitch ) : default;
		var aimLean = player ? builder.FloatParameter( AimLean ) : default;

		// A Selector picks its option once, when it starts playing, and then keeps it: CJ stayed standing in a seat
		// he got into, and never died or swam. Switch re-checks every frame, through a state machine.
		// A state machine used as a layer takes its weight and mask from its states, not from the layer: pass them here.
		GraphBuilder.Node Switch( GraphBuilder.Node fallback, float blend, params (GraphBuilder.Node Pose, GraphBuilder.Node When)[] options ) =>
			LayerSwitch( null, fallback, blend, options );

		GraphBuilder.Node LayerSwitch( GraphBuilder.LayerSettings layer, GraphBuilder.Node fallback, float blend, params (GraphBuilder.Node Pose, GraphBuilder.Node When)[] options )
		{
			GraphBuilder.StateMachineBuilder.StateSettings State() => layer is null ? new() : new() { LayerWeight = layer.Weight, LayerBoneMask = layer.BoneMask };
			var machine = builder.StateMachine();
			var states = new List<(GraphBuilder.StateMachineBuilder.State State, GraphBuilder.Node When)>
			{
				(machine.AddState( fallback, State() ), builder.Not( builder.Or( options.Select( o => o.When ).ToArray() ) )),
			};
			for ( var i = 0; i < options.Length; i++ )
			{
				// The first option that holds wins, as in a Selector.
				var when = i == 0 ? options[i].When : builder.And( options[i].When, builder.Not( builder.Or( options[..i].Select( o => o.When ).ToArray() ) ) );
				states.Add( (machine.AddState( options[i].Pose, State() ), when) );
			}
			for ( var from = 0; from < states.Count; from++ )
			for ( var to = 0; to < states.Count; to++ )
			{
				if ( from != to )
					machine.AddTransition( states[from].State, states[to].State, states[to].When, new GraphBuilder.TransitionSettings { Duration = blend } );
			}
			return machine;
		}

		// The same for an ID: the option named by the parameter's value, else the fallback.
		GraphBuilder.Node IdSwitch( GraphBuilder.Node id, GraphBuilder.Node fallback, float blend, params (string Id, GraphBuilder.Node Pose)[] options ) =>
			LayerIdSwitch( null, id, fallback, blend, options );

		GraphBuilder.Node LayerIdSwitch( GraphBuilder.LayerSettings layer, GraphBuilder.Node id, GraphBuilder.Node fallback, float blend, params (string Id, GraphBuilder.Node Pose)[] options ) =>
			LayerSwitch( layer, fallback, blend, options.Select( o => (o.Pose, builder.IdCompare( id, o.Id, true )) ).ToArray() );

		var locomotion = builder.BlendSpace( speed )
			.Add( 0, ClipNode( moves.Idle, true ) )
			.Add( moves.WalkSpeed, ClipNode( moves.Walk, true ) )
			.Add( moves.RunSpeed, ClipNode( moves.Run, true ) )
			.Add( moves.SprintSpeed, ClipNode( moves.Sprint, true ) );

		if ( !player )
		{
			return builder.Create( Switch( locomotion, 0.2f,
				(ClipNode( ("ped", DeathAnim), false ), dying),
				(ClipNode( JackedAnim, false ), jacked),
				(ClipNode( ("ped", SitAnim), true ), seated),
				(ClipNode( ("ped", FallAnim), true ), falling) ), Path );
		}

		GraphBuilder.Node Once( (string, string) a ) => ClipNode( a, false );

		// Carrying: rifles and shotguns held across the body, pistols at the side.
		var armed = builder.BlendSpace( speed )
			.Add( 0, ClipNode( ("ped", "IDLE_armed"), true ) )
			.Add( moves.WalkSpeed, ClipNode( ("ped", "WALK_armed"), true ) )
			.Add( moves.RunSpeed, ClipNode( ("ped", "run_armed"), true ) )
			.Add( moves.SprintSpeed, ClipNode( moves.Sprint, true ) );
		var oneHand = builder.BlendSpace( speed )
			.Add( 0, ClipNode( moves.Idle, true ) )
			.Add( moves.WalkSpeed, ClipNode( moves.Walk, true ) )
			.Add( moves.RunSpeed, ClipNode( ("ped", "run_1armed"), true ) )
			.Add( moves.SprintSpeed, ClipNode( moves.Sprint, true ) );
		var carrying = IdSwitch( hold, locomotion, 0.2f, ("twohand", armed), ("onehand", oneHand) );

		// Aiming: the legs strafe (the game's gun walk) while the body keeps facing the target.
		var gunMove = builder.BlendSpace2D( moveX, moveY )
			.Add( Vector2.Zero, ClipNode( ("ped", "Gun_stand"), true ) )
			.Add( new Vector2( 90, 0 ), ClipNode( ("ped", "GunMove_FWD"), true ) )
			.Add( new Vector2( -90, 0 ), ClipNode( ("ped", "GunMove_BWD"), true ) )
			.Add( new Vector2( 0, -90 ), ClipNode( ("ped", "GunMove_L"), true ) )
			.Add( new Vector2( 0, 90 ), ClipNode( ("ped", "GunMove_R"), true ) );

		var jumping = IdSwitch( jump, carrying, 0.1f,
			("launch", Once( ("ped", "JUMP_launch") )),
			("glide", ClipNode( ("ped", "JUMP_glide"), true )),
			("land", Once( ("ped", "JUMP_land") )) );

		var moving = Switch( jumping, 0.2f,
			(ClipNode( ("ped", FallAnim), true ), falling),
			(gunMove, aiming) );

		// The arms: the weapon's own fire animation (held at its aim while not firing, swung once for melee) and its reload.
		var upper = builder.BoneMaskSwitch( aiming, builder.BoneMask( UpperBody ), builder.BoneMask( 0f ), new() { SwitchDynamically = true, BlendTime = 0.15f } );
		var armsLayer = new GraphBuilder.LayerSettings { BoneMask = upper, Weight = builder.Constant( 1f ) };
		var arms = LayerIdSwitch( armsLayer, gun, builder.ReferencePose(), 0.1f, GunAnims.Select( g =>
		{
			var fire = Clip.Load( GtaSaMount.ResourcePath( GtaSaMount.ClipPath( model, g.Value.Fire.Ifp, g.Value.Fire.Anim ), ".anim" ) );
			var aim = builder.Pose( fire, new GraphBuilder.PoseSettings { FixedTime = AimTime } );
			var shooting = builder.Clip( fire, new() { Looping = true, SampleRootMotion = false } );
			var options = g.Value.Reload is { } reload
				? Switch( aim, 0.1f, (Once( reload ), reloading), (shooting, firing) )
				: Switch( aim, 0.1f, (shooting, firing) );
			return (g.Key, options);
		} ).ToArray() );

		var layered = builder.Layers( moving ).AddLayer( arms, armsLayer );

		// Whole-body states first: nothing layers over dying, sitting, swimming or climbing.
		var swim = Switch( builder.BlendSpace( speed ).Add( 0, ClipNode( Tread, true ) ).Add( 110, ClipNode( Breast, true ) ).Add( 260, ClipNode( Crawl, true ) ), 0.3f,
			(ClipNode( Under, true ), underwater) );
		var climbs = IdSwitch( climb, ClipNode( ("ped", "CLIMB_Stand"), false ), 0.1f,
			("jump", Once( ("ped", "CLIMB_jump") )),
			("pull", Once( ("ped", "CLIMB_Pull") )),
			("stand", Once( ("ped", "CLIMB_Stand") )) );
		// The chest leans to aim up and down; a pistol's arm is then straightened at the target.
		var leaning = builder.LookAt( layered, aimPitch, builder.Constant( 0f ), new GraphBuilder.LookAtSettings
		{
			// Angles are in the model's space; the chain is listed from the end to the root, weights descending.
			ReferenceBone = "root",
			Bones = [new GraphBuilder.LookAtBone( "spine_upper", 0.6f ), new GraphBuilder.LookAtBone( "spine", 0.4f )],
			Weight = aimLean,
			PitchLimit = 80,
			YawLimit = 0,
		} );
		var aimed = builder.TwoBoneIK( leaning, "r_hand", aimHand, new GraphBuilder.TwoBoneIKSettings { Enabled = armAim, WorldSpace = true, BlendTime = 0.12f } );

		// Astride a bike: a foot down when stopped, riding when moving, leaning with the bars.
		GraphBuilder.Node Riding( string style, (string, string) rideClip )
		{
			if ( !BikeAnims.TryGetValue( style, out var b ) ) return ClipNode( rideClip, true );
			return builder.BlendSpace2D( rideLean, rideSpeed )
				.Add( new Vector2( 0, 0 ), ClipNode( b.Still, true ) )
				.Add( new Vector2( 0, 100 ), ClipNode( rideClip, true ) )
				.Add( new Vector2( 100, 100 ), ClipNode( b.Left, true ) )
				.Add( new Vector2( -100, 100 ), ClipNode( b.Right, true ) );
		}
		var sitting = IdSwitch( ride, ClipNode( ("ped", SitAnim), true ), 0.1f,
			RideAnims.Select( r => (r.Key, Riding( r.Key, r.Value )) ).ToArray() );
		var carMoves = IdSwitch( carMove, sitting, 0.1f,
			("getin", Once( GetIn )),
			("getout", Once( GetOut )),
			("pullout", Once( PullOut )),
			("geton", IdSwitch( ride, Once( GetIn ), 0, BikeAnims.Select( b => (b.Key, Once( b.Value.GetOn )) ).ToArray() )),
			("getoff", IdSwitch( ride, Once( GetOut ), 0, BikeAnims.Select( b => (b.Key, Once( b.Value.GetOff )) ).ToArray() )) );
		var root = Switch( aimed, 0.2f,
			(ClipNode( ("ped", DeathAnim), false ), dying),
			(ClipNode( JackedAnim, false ), jacked),
			(carMoves, builder.Not( builder.IdCompare( carMove, "none", true ) )),
			(sitting, seated),
			(swim, swimming),
			(climbs, climbing) );
		return builder.Create( root, Path );
	}
}

/// <summary>The four locomotion clips a ped uses and how fast each one moves.</summary>
internal sealed record PedMoves(
	(string Ifp, string Anim) Idle, (string Ifp, string Anim) Walk, (string Ifp, string Anim) Run, (string Ifp, string Anim) Sprint,
	float WalkSpeed, float RunSpeed, float SprintSpeed );
