namespace GtaSa;

/// <summary>
/// How the player moves and looks, the way the game does it: CJ turns to run the way you push (the camera
/// orbits freely; he doesn't strafe), jogs at the speed of his own run animation and sprints at his sprint's,
/// jumps with the game's launch, glide and landing, climbs up walls and ledges, carries his weapon in his own
/// hand, and aims over the shoulder with the camera pulled in.
/// </summary>
public sealed partial class GtaPlayerBody
{
	/// <summary>How fast he moves while aiming: the game's gun walk.</summary>
	const float AimSpeed = 95;

	/// <summary>The camera: well behind and above on foot, close over the right shoulder while aiming (CJ on the left of the screen).</summary>
	static readonly Vector3 FootCamera = new( 190, 0, 28 ), AimCamera = new( 85, 32, 10 );

	float yaw;
	bool yawSet;
	float runSpeed = 225, sprintSpeed = 376;
	float? originalWalk, originalRun;
	Vector3 cameraOffset;

	TimeSince sinceGrounded, sinceLanded = 10, sinceJumped = 10, sinceFired = 10;
	float airTime;
	bool wasAirborne;

	bool aiming, firing, reloading;
	float aimTurn, aimLeanFix;

	/// <summary>Our own player has a gun up (not a melee weapon): the HUD draws the game's crosshair.</summary>
	public bool AimingGun => aiming && !Melee( gun ) && Controller.IsValid() && !Controller.IsProxy;

	/// <summary>For testing from the editor, where the mouse can't be held: aim as if the right button were down.</summary>
	[ConVar( "gtasa_debug_aim", Help = "Testing: aim as if the right mouse button were held." )]
	public static bool DebugAim { get; set; }

	static bool Melee( string group ) => group is "fists" or "bat" or "knife" or "chainsaw";
	string hold = "none", gun = "none";

	/// <summary>The jog and sprint of the ped's own animations, so his feet don't skate.</summary>
	void MatchSpeeds()
	{
		if ( !Controller.IsValid() || Controller.IsProxy ) return;
		if ( (Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount)?.MovesFor( Skin ) is not { } moves ) return;
		originalWalk ??= Controller.WalkSpeed;
		originalRun ??= Controller.RunSpeed;
		runSpeed = moves.RunSpeed;
		sprintSpeed = moves.SprintSpeed;
	}

	void RestoreController()
	{
		if ( !Controller.IsValid() ) return;
		if ( originalWalk is { } walk ) Controller.WalkSpeed = walk;
		if ( originalRun is { } run ) Controller.RunSpeed = run;
		Controller.UseInputControls = true;
		if ( Controller.Body.IsValid() ) Controller.Body.Gravity = true;
	}

	// ------------------------------------------------------------------ facing

	/// <summary>Which way he faces: where he's going, or where he's aiming.</summary>
	float Facing( bool local, bool swimming )
	{
		if ( !yawSet ) { yaw = Controller.EyeAngles.yaw; yawSet = true; }
		if ( Climbing ) { yaw = climbYaw; return yaw; }
		// First person: the body stays square under the camera, or he'd turn through it.
		if ( local && !Controller.ThirdPerson ) { yaw = Controller.EyeAngles.yaw; return yaw; }

		var target = yaw;
		var flat = velocity.WithZ( 0 );
		if ( local && aiming ) target = Controller.EyeAngles.yaw + aimTurn;
		else if ( local && swimming && flat.Length < 20 ) target = Controller.EyeAngles.yaw;
		else if ( flat.Length > 25 ) target = Rotation.LookAt( flat ).Yaw();

		// The game's turn: quick, but a turn, not a snap.
		var rate = aiming ? 20 : Controller.IsOnGround ? 10 : 3;
		yaw = Rotation.Slerp( Rotation.FromYaw( yaw ), Rotation.FromYaw( target ), 1 - MathF.Exp( -Time.Delta * rate ) ).Yaw();
		return yaw;
	}

	// ------------------------------------------------------------------ jumping

	void UpdateJump( bool airborne )
	{
		if ( Controller.IsOnGround || !airborne )
		{
			if ( wasAirborne && airTime > 0.35f ) sinceLanded = 0;
			sinceGrounded = 0;
			airTime = 0;
		}
		else airTime += Time.Delta;

		if ( airborne && !wasAirborne && Controller.Velocity.z > 60 ) sinceJumped = 0;
		wasAirborne = airborne;
	}

	string JumpStage()
	{
		if ( wasAirborne ) return sinceJumped < 0.3f ? "launch" : airTime > 0.2f ? "glide" : "none";
		var landing = velocity.WithZ( 0 ).Length > 100 ? 0.12f : 0.35f;
		return sinceLanded < landing ? "land" : "none";
	}

	// ------------------------------------------------------------------ weapons

	BaseCombatWeapon ActiveWeapon() =>
		Controller.GameObject.GetComponentsInChildren<BaseCombatWeapon>().FirstOrDefault( w => w.Active );

	/// <summary>How the weapon in hand is carried, and the game's animation group for aiming and firing it.</summary>
	static (string Hold, string Gun) Grip( BaseCombatWeapon weapon )
	{
		if ( weapon is null ) return ("none", "none");

		if ( weapon is GtaWeapon { GtaModel: { } model } )
		{
			var path = model.ResourcePath ?? "";
			var name = path[(path.LastIndexOf( '/' ) + 1)..].Replace( ".vmdl", "" );
			return name switch
			{
				"colt45" or "micro_uzi" or "tec9" => ("onehand", "colt45"),
				"silenced" => ("onehand", "silenced"),
				"desert_eagle" => ("onehand", "python"),
				"chromegun" => ("twohand", "shotgun"),
				"sawnoff" => ("onehand", "sawnoff"),
				"shotgspa" => ("twohand", "buddy"),
				"mp5lng" => ("twohand", "uzi"),
				"ak47" or "m4" => ("twohand", "rifle"),
				"cuntgun" or "sniper" => ("twohand", "sniper"),
				"minigun" => ("twohand", "flame"),
				"brassknuckle" => ("none", "fists"),
				"knifecur" => ("onehand", "knife"),
				"chnsaw" => ("twohand", "chainsaw"),
				"grenade" or "teargas" or "molotov" or "satchel" => ("onehand", "grenade"),
				"rocketla" or "heatseek" => ("twohand", "rocket"),
				"flame" or "fire_ex" => ("twohand", "flame"),
				"spraycan" => ("onehand", "spraycan"),
				_ => ("onehand", "bat"),
			};
		}

		// Sandbox's own: handguns in one hand, the rest (physgun, toolgun, rifles) in two.
		var type = weapon.GetType().Name.ToLowerInvariant();
		if ( type.Contains( "crowbar" ) ) return ("onehand", "bat");
		if ( type.Contains( "fist" ) ) return ("none", "fists");
		if ( type.Contains( "usp" ) || type.Contains( "colt" ) || type.Contains( "revolver" ) ) return ("onehand", "colt45");
		return ("twohand", "rifle");
	}

	/// <summary>The weapon's model in CJ's own right hand (sandbox puts it in its hidden citizen's).</summary>
	void HoldWeapons()
	{
		if ( !body.IsValid() || body.GetBoneObject( "r_hand" ) is not { } hand ) return;
		if ( ActiveWeapon() is not { WorldModel: { } model } weapon || !model.IsValid() || model.Parent == hand ) return;

		// The game's weapons are modelled in the hand's own space; sandbox's keep their grip from the citizen's hand.
		var local = global::Transform.Zero;
		if ( weapon is not GtaWeapon && Controller.Renderer?.GetBoneObject( "hand_R" ) is { } citizenHand )
			local = citizenHand.WorldTransform.ToLocal( model.WorldTransform );

		model.SetParent( hand, false );
		model.LocalTransform = local;
	}

	/// <summary>Hand weapon models back before the body's bones go (a new skin, or the body removed).</summary>
	void ReleaseWeapons()
	{
		if ( !Controller.IsValid() ) return;
		foreach ( var weapon in Controller.GameObject.GetComponentsInChildren<BaseCombatWeapon>( true ) )
		{
			if ( weapon.WorldModel is { } model && model.IsValid() && model.IsDescendant( GameObject ) )
				model.SetParent( Controller.GameObject, true );
		}
	}

	// ------------------------------------------------------------------ the graph

	void SetMotionParameters( bool busy )
	{
		var local = Controller.IsValid() && !Controller.IsProxy;
		var weapon = busy ? null : ActiveWeapon();
		(hold, gun) = Grip( weapon );

		if ( local && !busy && weapon is not null )
		{
			reloading = weapon.IsReloading;
			firing = Input.Down( "attack1" ) && !reloading;
			if ( firing ) sinceFired = 0;
			// Aiming with the right mouse; firing raises the gun too, and it stays up a moment after.
			// Melee weapons are only up for the swing.
			aiming = gun != "none" && (Melee( gun ) ? firing || sinceFired < 0.35f : Input.Down( "attack2" ) || DebugAim || firing || reloading || sinceFired < 0.6f);
			if ( aiming && !Melee( gun ) && gun != "grenade" && !ArmAimed ) PointGun( weapon );
			else
			{
				aimTurn = ArmAimed && aiming ? MathX.Lerp( aimTurn, 0, MathF.Min( 1, Time.Delta * 6 ) ) : 0;
				aimLeanFix = 0;
			}
		}
		else aiming = firing = reloading = false;

		// Strafing while aiming: speed along and across where he faces.
		var facing = Rotation.FromYaw( yaw );
		var flat = velocity.WithZ( 0 );
		var scale = 90 / MathF.Max( AimSpeed, 1 );

		var p = body.Animation.Parameters;
		p.Set( PedGraphLoader.Jump, busy ? "none" : JumpStage() );
		p.Set( PedGraphLoader.Climb, busy ? "none" : climbStage );
		p.Set( PedGraphLoader.Climbing, !busy && Climbing );
		p.Set( PedGraphLoader.Hold, hold );
		p.Set( PedGraphLoader.Gun, gun );
		p.Set( PedGraphLoader.Aiming, aiming );
		p.Set( PedGraphLoader.Firing, firing );
		p.Set( PedGraphLoader.Reloading, reloading );
		p.Set( PedGraphLoader.MoveX, Vector3.Dot( flat, facing.Forward ) * scale );
		p.Set( PedGraphLoader.MoveY, Vector3.Dot( flat, facing.Right ) * scale );

		// The game's aim IK: the chest leans to aim up and down, and a one-handed gun is held out at the target.
		var gunUp = aiming && !Melee( gun );
		p.Set( PedGraphLoader.AimLean, gunUp ? 1f : 0f );
		p.Set( PedGraphLoader.AimPitch, gunUp ? Math.Clamp( AimPitchDegrees() + aimLeanFix, -80, 80 ) : 0f );
		p.Set( PedGraphLoader.ArmAim, gunUp && ArmAimed );
		if ( gunUp && ArmAimed && ArmTarget() is { } hand ) p.Set( PedGraphLoader.AimHand, hand );

		if ( local && !Climbing )
		{
			Controller.WalkSpeed = aiming ? AimSpeed : runSpeed;
			Controller.RunSpeed = aiming ? AimSpeed : sprintSpeed;
		}
	}

	/// <summary>
	/// The aim animations hold the gun off to one side of the body's heading (the game straightens it with IK);
	/// turn the body by however far the barrel is off the camera's aim, so the gun points where you look.
	/// </summary>
	void PointGun( BaseCombatWeapon weapon )
	{
		if ( weapon?.WorldModel is not { } model || !model.IsValid() ) return;
		// The game's guns lie along its X axis (s&box's -Y) with the barrel at the far end; sandbox's point forward.
		var barrel = weapon is GtaWeapon ? model.WorldRotation.Right : model.WorldRotation.Forward;
		if ( barrel.WithZ( 0 ).Length < 0.1f ) return;

		var off = MathX.DeltaDegrees( Rotation.LookAt( barrel.WithZ( 0 ) ).Yaw(), Controller.EyeAngles.yaw );
		aimTurn = Math.Clamp( aimTurn + off * MathF.Min( 1, Time.Delta * 6 ), -80, 80 );

		// The chest's lean doesn't tilt a two-handed gun all the way: lean on until the barrel is level with the aim.
		var pitchOff = AimPitchDegrees() - Rotation.LookAt( barrel ).Pitch();
		aimLeanFix = Math.Clamp( aimLeanFix + pitchOff * MathF.Min( 1, Time.Delta * 6 ), -45, 45 );
	}

	/// <summary>One-handed guns are aimed with the arm, like the game's pistols, SMGs and sawn-off.</summary>
	bool ArmAimed => hold == "onehand" && !Melee( gun ) && gun != "grenade";

	/// <summary>Where the crosshair is: what the camera looks at, or straight along his aim for other players.</summary>
	Vector3 AimPoint()
	{
		var camera = Scene.Camera;
		var own = Controller.IsValid() && !Controller.IsProxy && camera.IsValid();
		var from = own ? camera.WorldPosition : Controller.EyePosition;
		var forward = own ? camera.WorldRotation.Forward : Controller.EyeAngles.Forward;
		var tr = Scene.Trace.Ray( from, from + forward * 8000 ).IgnoreGameObjectHierarchy( Controller.GameObject ).Run();
		// Too close (a wall right in front) would fold the arm up: aim through it instead.
		return tr.Hit && tr.Distance > 120 ? tr.EndPosition : from + forward * 8000;
	}

	/// <summary>How far down (positive, as pitch goes) or up the chest leans, toward the crosshair.</summary>
	float AimPitchDegrees()
	{
		if ( !body.TryGetBoneTransform( "spine_upper", out var chest ) ) return 0;
		var to = AimPoint() - chest.Position;
		return Math.Clamp( -MathF.Atan2( to.z, to.WithZ( 0 ).Length ) * 180 / MathF.PI, -70, 70 );
	}

	/// <summary>The right hand at arm's length toward the crosshair, turned so the gun's barrel points along the arm.</summary>
	Transform? ArmTarget()
	{
		if ( !body.TryGetBoneTransform( "r_upperarm", out var shoulder ) || !body.TryGetBoneTransform( "r_forearm", out var elbow )
			|| !body.TryGetBoneTransform( "r_hand", out var hand ) ) return null;
		var reach = shoulder.Position.Distance( elbow.Position ) + elbow.Position.Distance( hand.Position );
		var direction = (AimPoint() - shoulder.Position).Normal;
		// The game's guns lie along -Y of the hand (see PointGun): turn that onto the aim, the gun's top up.
		return new Transform( shoulder.Position + direction * reach * 0.97f, Rotation.LookAt( direction, Vector3.Up ) * Rotation.FromYaw( 90 ) );
	}

	// ------------------------------------------------------------------ camera

	void UseGtaCamera()
	{
		originalCameraOffset ??= Controller.CameraOffset;
		var want = aiming ? AimCamera : FootCamera;
		cameraOffset = cameraOffset == default ? want : cameraOffset.LerpTo( want, 1 - MathF.Exp( -Time.Delta * 10 ) );
		Controller.CameraOffset = cameraOffset;
	}

	// ------------------------------------------------------------------ climbing

	const float ClimbJumpTime = 0.3f, ClimbPullTime = 0.9f, ClimbStandTime = 0.55f;

	string climbStage = "none";
	TimeSince climbTime;
	Vector3 climbFrom, climbWall, climbTop, climbStandFrom;
	float climbYaw;

	public bool Climbing => climbStage != "none";

	SceneTrace ClimbTrace( Vector3 from, Vector3 to ) => Scene.Trace.Ray( from, to )
		.IgnoreGameObjectHierarchy( Controller.GameObject )
		.WithoutTags( "player", "trigger", "ragdoll", "debris", "npc", "playercontroller" );

	/// <summary>Jump at a wall up to a little over head height and he climbs it, like the game.</summary>
	void TryClimb()
	{
		if ( Input.Pressed( "jump" ) ) StartClimb();
	}

	/// <summary>Climb the wall or ledge in front, if there is one to climb. True if he started climbing.</summary>
	public bool StartClimb()
	{
		// The controller may have taken the jump already this frame, so just off the ground still counts.
		var grounded = Controller.IsOnGround || sinceGrounded < 0.15f;
		if ( Climbing || !grounded || Controller.IsSwimming || Controller.Body is null ) return false;
		if ( seat.IsValid() && seat.GetOccupant() == Controller ) return false;

		var forward = Rotation.FromYaw( yaw ).Forward;
		var wish = Controller.WishVelocity.WithZ( 0 );
		if ( wish.Length > 1 ) forward = wish.Normal;

		var feet = Controller.WorldPosition;
		var wall = ClimbTrace( feet + Vector3.Up * 40, feet + Vector3.Up * 40 + forward * 48 ).Run();
		if ( !wall.Hit || wall.Normal.z > 0.5f ) return false;

		// The top: just past the face for a fence or wall's edge, further in for a ledge or a roof.
		SceneTraceResult top = default;
		var over = wall.EndPosition;
		foreach ( var depth in new[] { 4f, 10f, 20f, 32f } )
		{
			over = wall.EndPosition + forward * depth;
			top = ClimbTrace( over.WithZ( feet.z + 250 ), over.WithZ( feet.z + 45 ) ).Run();
			if ( top.Hit && !top.StartedSolid && top.Normal.z > 0.7f ) break;
		}
		if ( !top.Hit || top.StartedSolid || top.Normal.z < 0.7f ) return false;

		var height = top.EndPosition.z - feet.z;
		if ( height < 55 || height > 240 ) return false;

		// Room to stand up there, and nothing in the way of getting over the edge.
		if ( ClimbTrace( top.EndPosition + Vector3.Up * 2, top.EndPosition + Vector3.Up * 72 ).Run().Hit ) return false;
		if ( ClimbTrace( feet.WithZ( top.EndPosition.z + 40 ), over.WithZ( top.EndPosition.z + 40 ) ).Run().Hit ) return false;

		climbFrom = feet;
		climbWall = (wall.EndPosition - forward * (Controller.BodyRadius + 2)).WithZ( feet.z );
		// Thin (a fence): over and down the far side is beyond this; stand on top, like the game's climb does.
		climbTop = top.EndPosition + forward * 10 + Vector3.Up * 2;
		climbYaw = Rotation.LookAt( forward ).Yaw();
		yaw = climbYaw;
		climbStandFrom = feet;
		climbStage = height > 120 ? "jump" : "stand";
		climbTime = 0;

		Controller.UseInputControls = false;
		Controller.Body.Gravity = false;
		Controller.Body.Velocity = Vector3.Zero;
		return true;
	}

	/// <summary>Moves him through the climb; true while climbing.</summary>
	bool UpdateClimb()
	{
		if ( !Climbing ) return false;
		if ( Controller.Body is not { } rb || (seat.IsValid() && seat.GetOccupant() == Controller) ) { EndClimb(); return false; }

		static float Ease( float t ) => t * t * (3 - 2 * t);
		var hang = climbWall.WithZ( climbTop.z - 64 );
		var ledge = climbWall.WithZ( climbTop.z );
		Vector3 at;

		switch ( climbStage )
		{
			case "jump":
				at = Vector3.Lerp( climbFrom, hang, Ease( Math.Min( 1, climbTime / ClimbJumpTime ) ) );
				if ( climbTime >= ClimbJumpTime ) { climbStage = "pull"; climbTime = 0; }
				break;
			case "pull":
				at = Vector3.Lerp( hang, ledge, Ease( Math.Min( 1, climbTime / ClimbPullTime ) ) );
				if ( climbTime >= ClimbPullTime ) { climbStage = "stand"; climbStandFrom = ledge; climbTime = 0; }
				break;
			default:
				// A low wall is one move: up and over. A high one finishes from the top of the pull.
				var t = Ease( Math.Min( 1, climbTime / ClimbStandTime ) );
				var lift = Vector3.Lerp( climbStandFrom, climbStandFrom.WithZ( climbTop.z ), MathF.Min( 1, t * 2 ) );
				at = lift.WithX( MathX.Lerp( climbStandFrom.x, climbTop.x, t ) ).WithY( MathX.Lerp( climbStandFrom.y, climbTop.y, t ) );
				if ( climbTime >= ClimbStandTime ) { Controller.GameObject.WorldPosition = climbTop; EndClimb(); return true; }
				break;
		}

		Controller.GameObject.WorldPosition = at;
		rb.Velocity = Vector3.Zero;
		return true;
	}

	void EndClimb()
	{
		climbStage = "none";
		Controller.UseInputControls = true;
		if ( Controller.Body.IsValid() )
		{
			Controller.Body.Gravity = true;
			Controller.Body.Velocity = Vector3.Zero;
		}
	}
}
