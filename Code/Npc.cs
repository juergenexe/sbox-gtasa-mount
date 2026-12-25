using Sandbox.Animation;
using Sandbox.Npcs;
using Sandbox.Npcs.Layers;
using Sandbox.Npcs.Schedules;

namespace GtaSa;

/// <summary>
/// A San Andreas pedestrian: wanders around, talks when you are near, cries out and runs when hurt,
/// and plays the game's death animation. Animations and voice come from the mounted game.
/// </summary>
[Library( "gtasa_ped" )]
public sealed class GtaPed : BaseNpc
{
	[Property] public string AnimationGraph { get; set; }
	[Property] public List<string> SpeechSounds { get; set; } = new();
	[Property] public List<string> PainSounds { get; set; } = new();

	/// <summary>How close (inches) someone has to be before the ped starts talking.</summary>
	[Property] public float ChatterRange { get; set; } = 400;


	/// <summary>Set while something walks the ped along the game's footpaths: it drives the walk animation.</summary>
	public Vector3? PathVelocity { get; set; }

	/// <summary>Colliders back on for a ped that spawned in a car with them off (so it couldn't knock the car about).</summary>
	public static void Solid( GameObject ped )
	{
		foreach ( var c in ped.GetComponentsInChildren<Collider>( true ) ) c.Enabled = true;
	}

	/// <summary>Police after someone: chases them instead of minding its own business.</summary>
	public GameObject Pursue { get; set; }

	/// <summary>What the ped is running from, if anything.</summary>
	public GameObject Threat => Fear > 0 && scaredOf.IsValid() ? scaredOf : null;

	TimeUntil nextChatter;
	GameObject attacker;
	SoundHandle voice;

	protected override void OnStart()
	{
		base.OnStart();
		if ( !string.IsNullOrEmpty( AnimationGraph ) )
			Renderer.Animation.Graph = Graph.Load( AnimationGraph );
		nextChatter = Random.Shared.Float( 3, 10 );
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if ( !GameObject.IsValid() ) return; // died and was swapped for a ragdoll during the update

		if ( voice.IsValid() ) voice.Position = WorldPosition + Vector3.Up * EyeHeight;
		CheckForThreats();

		if ( nextChatter && SomeoneNearby() )
		{
			Say( SpeechSounds );
			nextChatter = Random.Shared.Float( 8, 20 );
		}

		// Dragged out, thrown clear or got out: whichever way the ped left its seat, it stands up again.
		if ( !IsProxy && Seated != IsSeated )
		{
			Seated = IsSeated;
			SetSeated( IsSeated );
			standUp = !IsSeated;
		}
		if ( !IsProxy && jackedFrom is not null && BeingDraggedOut() ) return;
		if ( standUp && !IsProxy ) StandUp();

		if ( !Renderer.IsValid() || !Renderer.Animation.IsValid ) return;
		// Speed up at once, but ease down: changing plans (hit, scared) stops the ped for a moment, and that
		// shouldn't flash the standing idle between walking and running off.
		var speed = (PathVelocity ?? Animation.MoveVelocity).WithZ( 0 ).Length;
		shownSpeed = speed >= shownSpeed ? speed : MathX.Approach( shownSpeed, speed, 450 * Time.Delta );
		Renderer.Animation.Parameters.Set( PedGraphLoader.Speed, shownSpeed );
		Renderer.Animation.Parameters.Set( PedGraphLoader.Seated, Seated );
		Renderer.Animation.Parameters.Set( PedGraphLoader.Jacked, BeingJacked );
	}

	float shownSpeed;
	bool standUp;

	/// <summary>
	/// Out of a seat (got out, dragged out, bailed when scared): back on its feet on the ground, with its navigation
	/// on again. Without this it hangs in the air where the door was, frozen, until it's cleared away.
	/// </summary>
	void StandUp()
	{
		var body = GetComponent<Rigidbody>( true );
		// Thrown clear: let it land first.
		if ( body is { Enabled: true, MotionEnabled: true } && body.Velocity.Length > 20 ) return;
		standUp = false;

		var tr = Scene.Trace.Ray( WorldPosition + Vector3.Up * 60, WorldPosition + Vector3.Down * 400 )
			.IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "player", "npc", "trigger", "debris", "removable" ).Run();
		if ( tr.Hit ) WorldPosition = tr.HitPosition;
		WorldRotation = Rotation.FromYaw( WorldRotation.Yaw() );

		if ( body.IsValid() ) { body.Enabled = true; body.MotionEnabled = false; }
		Solid( GameObject );
		if ( GetComponent<GtaWalker>() is null && GetComponent<NavMeshAgent>( true ) is { } agent )
		{
			agent.Enabled = true;
			agent.SetAgentPosition( WorldPosition );
		}
		EndCurrentSchedule();
	}

	[Sync( SyncFlags.FromHost )] bool Seated { get; set; }
	Vector3 standingOffset;

	/// <summary>
	/// In a seat: play the game's car sitting pose with the pelvis on the seat, and take the ped's own collision
	/// out of the way so it doesn't drag on the car around it.
	/// </summary>
	protected override void OnSeatEnter( BaseChair chair )
	{
		base.OnSeatEnter( chair );
		Seated = true;
		SetSeated( true );
	}

	protected override void OnSeatExit( BaseChair chair )
	{
		base.OnSeatExit( chair );
		Seated = false;
		SetSeated( false );
	}

	void SetSeated( bool seated )
	{
		if ( Renderer.IsValid() )
		{
			var visual = Renderer.GameObject;
			if ( seated ) standingOffset = visual.LocalPosition;
			visual.LocalPosition = seated ? Vector3.Up * 14 : standingOffset;
		}

		foreach ( var collider in GameObject.GetComponentsInChildren<Collider>( true ) )
			collider.Enabled = !seated;
		if ( GetComponent<Rigidbody>( true ) is { } body ) body.Enabled = !seated;
	}

	Transform? jackedFrom;
	GameObject jackedBy;
	TimeUntil jackedEnds;
	[Sync( SyncFlags.FromHost )] bool BeingJacked { get; set; }

	/// <summary>
	/// The game's carjack from the victim's side: hauled out of the driver's door (standing at <paramref name="door"/>,
	/// the body's origin), thrown down on the road, then up and running.
	/// </summary>
	public void DraggedOut( BaseChair chair, Transform door, GameObject by )
	{
		jackedFrom = door;
		jackedBy = by;
		jackedEnds = PedGraphLoader.JackedSeconds;
		BeingJacked = true;
		ExitSeat( door.Position );
		Say( PainSounds );
	}

	/// <summary>While the jacked clip plays: held at the door, out of the way of physics. False once it's over.</summary>
	bool BeingDraggedOut()
	{
		var door = jackedFrom.Value;
		var lift = Renderer.IsValid() ? Renderer.GameObject.LocalPosition.z : 0;
		if ( !jackedEnds )
		{
			WorldPosition = door.Position - Vector3.Up * lift;
			WorldRotation = door.Rotation;
			foreach ( var collider in GameObject.GetComponentsInChildren<Collider>( true ) ) collider.Enabled = false;
			if ( GetComponent<Rigidbody>( true ) is { } body ) body.Enabled = false;
			return true;
		}

		// Down on the road where the clip left them, and off.
		WorldPosition = door.Position + door.Rotation * PedGraphLoader.JackedLanding - Vector3.Up * lift;
		jackedFrom = null;
		BeingJacked = false;
		SetSeated( false );
		standUp = true;
		if ( jackedBy.IsValid() ) Jacked( jackedBy );
		return false;
	}

	/// <summary>Pulled out of their car: shout, and get away from whoever did it.</summary>
	public void Jacked( GameObject by )
	{
		Say( PainSounds );
		Scare( by, 1 );
		EndCurrentSchedule();
	}

	bool SomeoneNearby() =>
		Scene.GetAllComponents<PlayerController>().Any( p => p.WorldPosition.Distance( WorldPosition ) < ChatterRange );

	void Say( List<string> lines )
	{
		if ( lines is null || lines.Count == 0 ) return;
		if ( voice.IsValid() && voice.IsPlaying ) return;

		var file = SoundFile.Load( Random.Shared.FromList( lines ) );
		if ( file is null ) return;

		voice = Sound.PlayFile( file );
		if ( voice.IsValid() )
		{
			voice.Position = WorldPosition + Vector3.Up * EyeHeight;
			voice.DistanceAttenuation = true;
			voice.Distance = 1500;
		}
	}

	// Fear: what scared the ped, how much (0-1) and when. It holds for a few seconds, then fades.
	GameObject scaredOf;
	float peakFear;
	TimeSince sinceScared;
	bool fleeing, hurt;
	TimeSince sinceLooked = 0;
	TimeSince sinceChecked;

	float Fear => sinceScared < 6 ? peakFear : MathF.Max( 0, peakFear - (sinceScared - 6) * 0.15f );

	void Scare( GameObject source, float amount )
	{
		if ( !source.IsValid() || source == GameObject ) return;
		if ( amount >= Fear ) scaredOf = source;
		peakFear = MathF.Max( Fear, amount );
		sinceScared = 0;
	}

	protected override BaseSchedule SelectSchedule()
	{
		if ( Pursue.IsValid() && GetComponent<GtaCop>() is not null )
		{
			// Police come right up to you, to cuff you (or club you); sandbox's follow keeps a polite five metres off.
			attacker = null;
			var chase = GetSchedule<ChaseSchedule>();
			chase.Target = Pursue;
			return chase;
		}

		if ( Pursue.IsValid() )
		{
			attacker = null;
			var follow = GetSchedule<FollowSchedule>();
			follow.Target = Pursue;
			return follow;
		}

		if ( attacker.IsValid() ) Scare( attacker, 1 );
		attacker = null;

		if ( Senses?.Disturbance is { } heard ) Scare( heard.Source, 0.8f );
		// A gun in hand (even pointed) doesn't scare anyone; shots and getting hurt do.

		// Walking the game's footpaths: the walker does the moving (and the running away), along the paths.
		// Sandbox's own wander and flee would take the ped across roads and fields on the navmesh instead.
		var walker = GetComponent<GtaWalker>();

		if ( Fear > 0 && scaredOf.IsValid() )
		{
			if ( !fleeing ) Say( hurt ? PainSounds : SpeechSounds );
			hurt = false;
			fleeing = true;
			if ( walker.IsValid() ) return GetSchedule<IdleSchedule>();

			var flee = GetSchedule<FleeSchedule>();
			flee.Source = scaredOf;
			flee.PanicLevel = Fear;
			return flee;
		}

		fleeing = false;
		scaredOf = null;

		// Walked into: step out of the way and say something about it.
		if ( Senses?.GetPushingPlayer() is { } pusher && pusher.IsValid() )
		{
			Say( SpeechSounds );
			var aside = GetSchedule<MoveAsideSchedule>();
			aside.Blocker = pusher;
			return aside;
		}

		// Now and then, turn to look at a player standing close by.
		if ( sinceLooked > 10 && NearestPlayer( 250 ) is { } near && Random.Shared.Float() < 0.6f )
		{
			sinceLooked = 0;
			var look = GetSchedule<LookAtSchedule>();
			look.Target = near;
			return look;
		}

		return walker.IsValid() ? GetSchedule<IdleSchedule>() : GetSchedule<WanderSchedule>();
	}

	/// <summary>A gunshot or a shove only changes what the ped does if it stops what it's doing.</summary>
	void CheckForThreats()
	{
		if ( !Networking.IsHost || IsSeated || sinceChecked < 0.25f ) return;
		sinceChecked = 0;

		var threatened = Senses?.Disturbance is not null;
		var pushed = Senses?.GetPushingPlayer().IsValid() ?? false;
		if ( (threatened && !fleeing) || (pushed && !fleeing) ) EndCurrentSchedule();
	}

	GameObject NearestPlayer( float range ) => Scene.GetAllComponents<PlayerController>()
		.Where( p => p.WorldPosition.Distance( WorldPosition ) < range )
		.OrderBy( p => p.WorldPosition.Distance( WorldPosition ) )
		.Select( p => p.GameObject ).FirstOrDefault();

	protected override void OnDamaged( IDamageable.DamageEvent e )
	{
		GtaWanted.Crime( e.Instigator, GetComponent<GtaCop>().IsValid() ? 2 : 1 );

		// Gang members don't run: they fire back, and call their homies in.
		if ( GetComponent<GtaGangster>() is { } gangster && e.Instigator.IsValid() && e.Instigator != GameObject )
		{
			gangster.Fight( e.Instigator );
			Say( PainSounds );
			if ( gangster.Enemy.IsValid() ) { attacker = null; fleeing = false; EndCurrentSchedule(); return; }
		}

		attacker = e.Instigator;
		Say( PainSounds );
		hurt = true;
		fleeing = false;
		EndCurrentSchedule();
	}

	/// <summary>A last cry, then the engine leaves the body behind as a ragdoll.</summary>
	protected override void OnDeath( IDamageable.DeathEvent death )
	{
		// Killing a cop brings more heat; anyone else gets you noticed. People drop the cash they had on them.
		GtaWanted.Crime( death.Instigator, GetComponent<GtaCop>().IsValid() ? 3 : 1, extra: 1 );
		if ( !GetComponent<GtaCop>().IsValid() ) GtaPickups.DropMoney( WorldPosition, Random.Shared.Int( 5, 60 ) );
		Say( PainSounds );
		base.OnDeath( death );
	}
}

/// <summary>
/// entities/npcs/gtasa_&lt;ped&gt;.prefab: the ped model with its animation graph, walk speeds and voice.
/// </summary>
internal sealed class PedPrefabLoader( string model, string title, bool female, int gang = -1 ) : ResourceLoader<GtaSaMount>
{
	PrefabFile prefab;

	protected override async Task<object> LoadAsync()
	{
		var modelPath = GtaSaMount.ResourcePath( $"peds/{model}", ".vmdl" );
		var mdl = await Host.GetByPath( modelPath ).GetOrCreate() as Model;
		if ( mdl is null || mdl.IsError ) return null;

		var moves = Host.MovesFor( model );
		var (speech, pain) = Host.Voices.For( model, female );

		var builder = new PrefabBuilder().WithName( Path )
			.WithMetadata( "Title", title )
			.WithMetadata( "Group", Host.Title )
			.WithMetadata( "PreviewModel", modelPath );

		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;

			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			go.Tags.Add( "npc" );

			// GTA peds have their origin at the pelvis: lift the model so its feet are on the ground.
			var visual = new GameObject( go, true, "Model" ) { LocalPosition = Vector3.Up * FootLift( mdl ) };
			var renderer = visual.AddComponent<SkinnedModelRenderer>();
			renderer.Model = mdl;
			renderer.UseAnimGraph = true;

			// Bullets and melee hit the model's flesh hitboxes (built on the skeleton), so hits bleed and headshots count.
			var hitboxes = visual.AddComponent<ModelHitboxes>();
			hitboxes.Renderer = renderer;
			hitboxes.Target = go;

			// A solid collider, so the ped can be bumped into, shot and hit. (Weapons skip anything tagged playercontroller.)
			var hull = new GameObject( go, true, "Collider" );
			// Slimmer than the body and below the head, so it stops players without stealing hits from the hitboxes.
			var capsule = hull.AddComponent<CapsuleCollider>();
			capsule.Radius = 9;
			capsule.Start = Vector3.Up * 10;
			capsule.End = Vector3.Up * 42;
			capsule.Surface = Surface.FindByName( "flesh" );

			var body = go.AddComponent<Rigidbody>();
			body.MotionEnabled = false;
			// Thrown or slammed into something hard enough, it hurts (and Sandbox leaves blood where it hit).
			body.EnableImpactDamage = true;
			body.MinImpactDamageSpeed = 500;
			body.CollisionEventsEnabled = true;
			body.Locking = new PhysicsLock { Pitch = true, Roll = true };

			var agent = go.AddComponent<NavMeshAgent>();
			agent.Radius = 12;
			agent.Height = 70;
			// Walk, don't jump gaps or drop off ledges like a stuntman: GTA peds stay on the pavement.
			agent.AllowAllLinkTypes = false;

			var navigation = go.AddComponent<NavigationLayer>();
			navigation.MovementMode = NavigationLayer.MovementModes.Kinematic;
			navigation.WalkSpeed = moves.WalkSpeed;
			navigation.RunSpeed = moves.SprintSpeed;

			go.AddComponent<SensesLayer>();
			var animation = go.AddComponent<AnimationLayer>();
			animation.EnableFootstepSounds = true;

			var npc = go.AddComponent<GtaPed>();
			npc.DisplayName = title;
			npc.Faction = "gtasa_peds";
			npc.Renderer = renderer;
			npc.Animation = animation;
			npc.EyeHeight = 64;
			npc.AnimationGraph = GtaSaMount.ResourcePath( GtaSaMount.GraphPath( model ), ".ag" );
			npc.SpeechSounds = speech?.Sounds.Select( s => GtaSaMount.ResourcePath( Host.SoundPath( s ), ".vsnd" ) ).ToList() ?? new();
			npc.PainSounds = pain?.Sounds.Select( s => GtaSaMount.ResourcePath( Host.SoundPath( s ), ".vsnd" ) ).ToList() ?? new();

			if ( gang >= 0 ) go.AddComponent<GtaGangster>().Gang = gang;
		}

		return prefab = builder.Create();
	}

	/// <summary>
	/// How far below the origin the feet are. The mesh is stored lying down and the skeleton stands it up, so measure
	/// along the body (pelvis to head), not along the model's z.
	/// </summary>
	internal static float FootLift( Model mdl )
	{
		var up = Vector3.Up;
		if ( mdl.Bones.HasBone( "head" ) && mdl.Bones.HasBone( "pelvis" ) )
		{
			var axis = mdl.GetBoneTransform( "head" ).Position - mdl.GetBoneTransform( "pelvis" ).Position;
			if ( axis.Length > 1 ) up = axis.Normal;
		}

		var b = mdl.Bounds;
		var lowest = float.MaxValue;
		foreach ( var x in new[] { b.Mins.x, b.Maxs.x } )
			foreach ( var y in new[] { b.Mins.y, b.Maxs.y } )
				foreach ( var z in new[] { b.Mins.z, b.Maxs.z } )
					lowest = MathF.Min( lowest, Vector3.Dot( new Vector3( x, y, z ), up ) );

		return Math.Clamp( -lowest, 0, 80 );
	}

	protected override void Shutdown() => PrefabBuilder.Destroy( prefab );
}

/// <summary>Run up to someone, to arm's length, and face them.</summary>
internal sealed class ChaseSchedule : BaseSchedule
{
	public GameObject Target { get; set; }

	protected override void OnStart()
	{
		if ( !Target.IsValid() ) return;
		AddTask( new Sandbox.Npcs.Tasks.MoveToTask( Target, 30 ) );
		AddTask( new Sandbox.Npcs.Tasks.LookAtTask( Target ) );
		AddTask( new Sandbox.Npcs.Tasks.WaitTask( 0.2f ) );
	}
}

/// <summary>Turn to look at someone for a moment.</summary>
internal sealed class LookAtSchedule : BaseSchedule
{
	public GameObject Target { get; set; }

	protected override void OnStart()
	{
		if ( !Target.IsValid() ) return;
		AddTask( new Sandbox.Npcs.Tasks.LookAtTask( Target ) );
		AddTask( new Sandbox.Npcs.Tasks.WaitTask( Random.Shared.Float( 1.5f, 3f ) ) );
	}
}
