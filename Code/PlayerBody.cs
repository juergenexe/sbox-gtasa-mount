using Sandbox.Animation;

namespace GtaSa;

/// <summary>
/// On San Andreas maps every player looks like a San Andreas ped: CJ by default, or any ped picked with
/// <c>gtasa_skin</c>. Sandbox's citizen keeps running underneath (weapons, hitboxes and its animator still use it)
/// but isn't drawn; the ped follows it and plays the game's own walk, run, sprint, fall and car animations.
/// </summary>
public sealed class GtaPlayers : Component
{
	TimeUntil nextScan;
	bool sharedOwn;
	TimeSince sinceShared = 10;

	protected override void OnUpdate()
	{
		if ( !nextScan ) return;
		nextScan = 1;

		foreach ( var controller in Scene.GetAllComponents<PlayerController>() )
		{
			var existing = controller.GetComponentInChildren<GtaPlayerBody>( true );

			// Playing as yourself: no ped over the top, Sandbox's own body and animations as everywhere else.
			if ( OwnBody( controller ) )
			{
				existing?.GameObject.Destroy();
				continue;
			}

			if ( existing is not null ) continue;
			var go = new GameObject( controller.GameObject, true, "gta body" ) { NetworkMode = NetworkMode.Never };
			go.AddComponent<GtaPlayerBody>().Controller = controller;
		}

		// Tell everyone (and anyone who joined since) whether we play as a ped or as ourselves.
		if ( Scene.GetAllComponents<PlayerController>().FirstOrDefault( c => !c.IsProxy ) is { } local
			&& (GtaPlayerBody.PlaysAsSelf != sharedOwn || sinceShared > 5) )
		{
			sharedOwn = GtaPlayerBody.PlaysAsSelf;
			sinceShared = 0;
			ShareOwnBody( local.GameObject.Id, sharedOwn );
		}
	}

	/// <summary>Players who play as their own Sandbox body rather than a San Andreas ped.</summary>
	static readonly HashSet<Guid> ownBodies = new();

	static bool OwnBody( PlayerController controller ) =>
		controller.IsProxy ? ownBodies.Contains( controller.GameObject.Id ) : GtaPlayerBody.PlaysAsSelf;

	[Rpc.Broadcast]
	static void ShareOwnBody( Guid player, bool own )
	{
		if ( own ) ownBodies.Add( player );
		else ownBodies.Remove( player );
	}

	protected override void OnDisabled()
	{
		foreach ( var body in Scene.GetAllComponents<GtaPlayerBody>().ToList() )
			body.GameObject.Destroy();
	}
}

public sealed partial class GtaPlayerBody : Component, Component.IDamageable.IEvents
{
	/// <summary>The ped you play as on San Andreas maps (any ped's model name; cj for CJ). Others see it too.</summary>
	[ConVar( "gtasa_skin", Saved = true, Help = "Play as any San Andreas ped on its maps, e.g. gtasa_skin fam1. gtasa_skin cj for CJ, gtasa_skin own for your own Sandbox body." )]
	public static string LocalSkin { get; set; } = GtaSaMount.PlayerModel;

	/// <summary>Off: play San Andreas maps as your own Sandbox body (your avatar and its animations) instead of CJ or another ped.</summary>
	[ConVar( "gtasa_cj", Saved = true, Help = "1 (default): play San Andreas maps as CJ (or the ped in gtasa_skin). 0: play as your own Sandbox body." )]
	public static bool UsePed { get; set; } = true;

	/// <summary>Whether the local player plays as their own Sandbox body: gtasa_cj 0, or gtasa_skin own.</summary>
	public static bool PlaysAsSelf => !UsePed || LocalSkin?.Trim().ToLowerInvariant() is "own" or "self" or "sandbox" or "none";


	[Property] public PlayerController Controller { get; set; }

	public string Skin { get; private set; }

	SkinnedModelRenderer body;
	Vector3 lastPosition;
	Vector3 velocity;
	TimeUntil nextShare;
	Vector3? originalCameraOffset;
	Component player;
	TypeDescription playerType;

	protected override void OnStart()
	{
		body = AddComponent<SkinnedModelRenderer>();
		body.UseAnimGraph = true;
		lastPosition = WorldPosition;
		Choose( Controller.IsValid() && !Controller.IsProxy ? LocalSkin : GtaSaMount.PlayerModel );

		// Sandbox's Player component (not referenced from the mount): tells us when the player is driving.
		foreach ( var c in Controller?.GetComponents<Component>() ?? [] )
		{
			var type = TypeLibrary.GetType( c.GetType() );
			if ( type?.GetProperty( "IsDriving" ) is null ) continue;
			player = c;
			playerType = type;
			break;
		}
	}

	/// <summary>Switch to another ped's model and animations. Unknown names are ignored.</summary>
	public void Choose( string ped )
	{
		ped = string.IsNullOrWhiteSpace( ped ) ? GtaSaMount.PlayerModel : ped.Trim().ToLowerInvariant();
		if ( ped == Skin || !body.IsValid() ) return;

		var model = Model.Load( GtaSaMount.ResourcePath( $"peds/{ped}", ".vmdl" ) );
		if ( model is null || model.IsError || !model.Bones.HasBone( "pelvis" ) )
		{
			if ( Controller.IsValid() && !Controller.IsProxy ) Log.Warning( $"[gtasa] No ped called \"{ped}\"" );
			return;
		}

		Skin = ped;
		ReleaseWeapons();
		body.Model = model;
		body.CreateBoneObjects = true;
		footLift = PedPrefabLoader.FootLift( model );
		body.LocalPosition = Vector3.Up * footLift;
		body.Animation.Graph = Graph.Load( GtaSaMount.ResourcePath( GtaSaMount.PlayerGraphPath( ped ), ".ag" ) );
		MatchSpeeds();
	}

	/// <summary>How far below the surface CJ's feet hang while he swims on top: head and shoulders out, like the game.</summary>
	const float FloatDepth = 1.1f;

	protected override void OnFixedUpdate()
	{
		if ( Controller.IsValid() && !Controller.IsProxy && UpdateClimb() ) return;
		// Afloat at the surface unless diving (crouch): s&box's swimming leaves you wherever you stopped.
		if ( !Controller.IsValid() || Controller.IsProxy || !Controller.IsSwimming || Input.Down( "duck" ) ) return;
		if ( GtaWater.SurfaceAt( Scene, WorldPosition ) is not { } surface || Controller.Body is not { } rb ) return;
		var target = surface - FloatDepth * GtaConvert.Scale;
		var z = WorldPosition.z;
		if ( z >= target ) return;
		// Bob back up (the swim movement overrides velocity, so move the body itself).
		var root = Controller.GameObject;
		root.WorldPosition = root.WorldPosition.WithZ( MathX.Lerp( z, target, MathF.Min( 1, Time.Delta * 3 ) ) );
		if ( rb.Velocity.z < 0 ) rb.Velocity = rb.Velocity.WithZ( 0 );
	}

	protected override void OnUpdate()
	{
		if ( !Controller.IsValid() || !body.IsValid() ) return;

		var local = !Controller.IsProxy;
		if ( local )
		{
			if ( !string.Equals( Skin, LocalSkin, StringComparison.OrdinalIgnoreCase ) )
			{
				Choose( LocalSkin );
				nextShare = 0;
			}

			// Tell everyone (and anyone who joined since) which ped we are.
			if ( nextShare && Skin != GtaSaMount.PlayerModel )
			{
				nextShare = 5;
				ShareSkin( Controller.GameObject.Id, Skin );
			}

			UseGtaCamera();
			TryClimb();
		}

		// Measured from movement, so it works the same for everyone else's player as for our own.
		var delta = Time.Delta > 0 ? (WorldPosition - lastPosition) / Time.Delta : Vector3.Zero;
		lastPosition = WorldPosition;
		if ( delta.Length > 2000 ) delta = Vector3.Zero; // teleported
		velocity = velocity.LerpTo( delta, MathF.Min( 1, Time.Delta * 10 ) );

		// In a seat (a car's, or any chair): sat in the game's pose, on the seat, facing the way it does.
		if ( sinceSeatCheck > 0.25f )
		{
			sinceSeatCheck = 0;
			seat = Scene.GetAllComponents<BaseChair>().FirstOrDefault( c => c.GetOccupant() == Controller );
		}
		// The seat we're parented to, at once: the get-in clip has to start the frame we sit.
		if ( Controller.GameObject.Parent?.Components.GetInAncestorsOrSelf<BaseChair>() is { } holder && holder.GetOccupant() == Controller ) seat = holder;
		var driving = seat.IsValid() && seat.GetOccupant() == Controller;
		UpdateCarMove( driving ? seat : null );
		var swimming = !driving && Controller.IsSwimming;
		var underwater = swimming && GtaWater.SurfaceAt( Scene, WorldPosition ) is { } surface && WorldPosition.z < surface - FloatDepth * GtaConvert.Scale - 30;
		var airborne = !driving && !swimming && !Climbing && !Controller.IsOnGround;
		var falling = airborne && sinceGrounded > 0.9f && velocity.z < -300;
		UpdateJump( airborne );

		if ( CarMovePlacement() is { } placed )
		{
			body.WorldTransform = placed;
		}
		else if ( driving && seat.SeatPosition.IsValid() )
		{
			body.WorldPosition = seat.SeatPosition.WorldPosition + seat.SeatPosition.WorldRotation * (Vector3.Up * 6 + RideOffset( seat ));
			body.WorldRotation = seat.SeatPosition.WorldRotation;
		}
		else
		{
			body.LocalPosition = Vector3.Up * footLift;
			body.WorldRotation = Rotation.FromYaw( Facing( local, swimming ) );
		}

		HoldWeapons();

		if ( body.Animation.IsValid )
		{
			body.Animation.Parameters.Set( PedGraphLoader.Speed, driving ? 0 : velocity.WithZ( 0 ).Length );
			body.Animation.Parameters.Set( PedGraphLoader.Seated, driving );
			var craft = driving ? seat.GameObject.Root.GetComponent<GtaCraft>() : null;
			var ride = MovingBikeStyle ?? (craft is { RideStyle: { } r } && PedGraphLoader.RideAnims.ContainsKey( r ) ? r : "car");
			body.Animation.Parameters.Set( PedGraphLoader.Ride, ride );
			if ( craft.IsValid() && craft.GetComponent<Rigidbody>() is { } bike )
			{
				body.Animation.Parameters.Set( PedGraphLoader.RideSpeed, MathF.Min( MathF.Abs( Vector3.Dot( bike.Velocity, craft.WorldRotation.Forward ) ), 100 ) );
				body.Animation.Parameters.Set( PedGraphLoader.RideLean, craft.Steer * 100 * Math.Clamp( bike.Velocity.Length / 150, 0, 1 ) );
			}
			body.Animation.Parameters.Set( PedGraphLoader.Falling, falling );
			body.Animation.Parameters.Set( PedGraphLoader.CarMove, carMove );
			body.Animation.Parameters.Set( PedGraphLoader.Swimming, swimming );
			body.Animation.Parameters.Set( PedGraphLoader.Underwater, underwater );
			SetMotionParameters( driving || swimming );
		}

		// Our own body only shows in third person; in first person it still casts its shadow.
		body.RenderType = local && !Controller.ThirdPerson ? ModelRenderer.ShadowRenderType.ShadowsOnly : ModelRenderer.ShadowRenderType.On;
	}

	/// <summary>Swap Sandbox's corpse (a copy of its citizen) for this ped's own ragdoll.</summary>
	void LeaveCorpse()
	{
		if ( !body.IsValid() || body.Model is null || body.Model.IsError || Scene is null || !Scene.IsValid() ) return;

		var at = body.WorldPosition;
		var copy = Scene.FindAllWithTag( "ragdoll" )
			.Where( o => o.Name == "Ragdoll" && o.GetComponent<GtaCorpse>() is null && o.WorldPosition.Distance( at ) < 250 )
			.OrderBy( o => o.WorldPosition.Distance( at ) ).FirstOrDefault();
		if ( copy is null ) return;

		var ped = new GameObject( true, "gta corpse" ) { WorldTransform = body.WorldTransform };
		ped.Tags.Add( "ragdoll" );
		var renderer = ped.AddComponent<SkinnedModelRenderer>();
		renderer.Model = body.Model;
		renderer.UseAnimGraph = false;
		renderer.CreateBoneObjects = true;

		var physics = ped.AddComponent<ModelPhysics>();
		physics.Model = body.Model;
		physics.Renderer = renderer;
		physics.CopyBonesFrom( body, true );

		// Thrown like Sandbox threw its corpse, which then stops being simulated.
		if ( copy.GetComponent<ModelPhysics>() is { } thrown )
		{
			if ( thrown.PhysicsGroup is { } from && physics.PhysicsGroup is { } to )
			{
				var bodies = from.Bodies.ToList();
				if ( bodies.Count > 0 )
				{
					to.Velocity = bodies.Aggregate( Vector3.Zero, ( v, b ) => v + b.Velocity ) / bodies.Count;
					to.AngularVelocity = bodies[0].AngularVelocity;
				}
			}
			thrown.Enabled = false;
		}

		copy.AddComponent<GtaCorpse>().Ped = ped;
	}

	/// <summary>
	/// Astride a bike the game's riding clips sit the hips back and up on the saddle, not down at the seat frame the
	/// way a car's do: without this CJ sat down in the tank with his feet on the road.
	/// </summary>
	[ConVar( "gtasa_bike_seat" )] public static string BikeSeatTune { get; set; } = "";
	static Vector3 RideOffset( BaseChair chair )
	{
		if ( chair.GameObject.Root.GetComponent<GtaCraft>() is not { Kind: GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx } craft ) return Vector3.Zero;
		var t = BikeSeatTune.Split( ',' );
		if ( t.Length == 3 && float.TryParse( t[0], out var x ) && float.TryParse( t[1], out var y ) && float.TryParse( t[2], out var z ) ) return new Vector3( x, y, z );
		return craft.RideStyle switch
		{
			"bikeh" => new Vector3( 4, 0, 0 ), // choppers: low and laid back
			_ => new Vector3( -4, 0, 11 ),
		};
	}

	BaseChair seat;
	TimeSince sinceSeatCheck = 1;
	float footLift;

	protected override void OnPreRender()
	{
		foreach ( var r in Citizen() ) r.SceneObject?.RenderingEnabled = false;
	}

	/// <summary>Sandbox announces the death after making its corpse and before removing the player: swap it then.</summary>
	TimeSince sinceOuch = 10;

	/// <summary>CJ grunts and yells when he's hurt, in his own voice.</summary>
	void Component.IDamageable.IEvents.OnDamaged( Component.IDamageable.DamageEvent e )
	{
		if ( !Controller.IsValid() || e.Victim != Controller.GameObject || sinceOuch < 0.45f ) return;
		sinceOuch = 0;
		Ouch();
	}

	[Rpc.Broadcast]
	void Ouch()
	{
		var mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		var lines = mount?.Voices?.PlayerPain;
		if ( lines is not { Count: > 0 } || SoundFile.Load( Random.Shared.FromList( lines ) ) is not { } file ) return;
		if ( voice.IsValid() && voice.IsPlaying ) voice.Stop();
		voice = Sound.PlayFile( file );
		if ( voice.IsValid() ) voice.Position = WorldPosition + Vector3.Up * 60;
	}

	SoundHandle voice;

	void Component.IDamageable.IEvents.OnDied( Component.IDamageable.DeathEvent death )
	{
		if ( !Controller.IsValid() || death.Victim != Controller.GameObject ) return;
		LeaveCorpse();
		Ouch();
		if ( !Controller.IsProxy ) GtaHud.ShowMessage( "wasted" );
		GtaWanted.Clear();
	}

	protected override void OnDestroy()
	{
		foreach ( var r in Citizen() ) r.SceneObject?.RenderingEnabled = true;
		if ( originalCameraOffset is { } offset && Controller.IsValid() ) Controller.CameraOffset = offset;
		RestoreController();
		ReleaseWeapons();
	}

	/// <summary>Sandbox's citizen and the clothes bone-merged onto it, but not what it's holding.</summary>
	IEnumerable<ModelRenderer> Citizen()
	{
		var citizen = Controller.IsValid() ? Controller.Renderer : null;
		if ( !citizen.IsValid() ) yield break;

		yield return citizen;
		foreach ( var r in citizen.GameObject.GetComponentsInChildren<SkinnedModelRenderer>() )
			if ( r != citizen && r.BoneMergeTarget == citizen ) yield return r;
	}


	[Rpc.Broadcast]
	static void ShareSkin( Guid player, string ped )
	{
		var go = Game.ActiveScene?.Directory.FindByGuid( player );
		var body = go?.GetComponentInChildren<GtaPlayerBody>( true );
		if ( body is not null && body.Controller.IsValid() && body.Controller.IsProxy ) body.Choose( ped );
	}
}

/// <summary>
/// Sandbox leaves a copy of its citizen behind when a player dies. On a GTA map the player is a ped, so the ped
/// becomes the corpse instead: its own ragdoll, from the pose it died in, thrown the way Sandbox threw its copy.
/// The citizen copy stays hidden and follows along, since the death camera watches it.
/// </summary>
public sealed class GtaCorpse : Component
{
	public GameObject Ped { get; set; }

	protected override void OnUpdate()
	{
		if ( !Ped.IsValid() ) return;
		var pelvis = Ped.GetComponent<SkinnedModelRenderer>()?.GetBoneObject( "pelvis" );
		WorldPosition = (pelvis ?? Ped).WorldPosition;
	}

	protected override void OnPreRender()
	{
		foreach ( var r in GetComponentsInChildren<ModelRenderer>() ) r.SceneObject?.RenderingEnabled = false;
	}

	protected override void OnDestroy()
	{
		if ( Ped.IsValid() ) Ped.Destroy();
	}
}

/// <summary>Where the water's surface is, from the map's water volumes.</summary>
public static class GtaWater
{
	static Scene cachedFor;
	static List<(BBox Bounds, float Top)> volumes;

	public static float? SurfaceAt( Scene scene, Vector3 at )
	{
		if ( scene is null ) return null;
		if ( cachedFor != scene || volumes is null || volumes.Count == 0 && Time.Now % 5 < Time.Delta )
		{
			cachedFor = scene;
			volumes = scene.GetAllComponents<WaterVolume>()
				.Select( w => w.GetComponent<BoxCollider>() )
				.Where( b => b.IsValid() )
				.Select( b => { var c = b.WorldPosition; var h = b.Scale / 2; return (new BBox( c - h, c + h ), c.z + h.z); } )
				.ToList();
		}

		foreach ( var (bounds, top) in volumes )
			if ( at.x >= bounds.Mins.x && at.x <= bounds.Maxs.x && at.y >= bounds.Mins.y && at.y <= bounds.Maxs.y && at.z <= top + 100 && at.z >= bounds.Mins.z )
				return top;
		return null;
	}
}
