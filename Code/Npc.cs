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

	[Sync( SyncFlags.FromHost )] bool Dying { get; set; }

	TimeUntil finishDeath;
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

		if ( Dying && Networking.IsHost && finishDeath )
		{
			FinishDeath();
			return;
		}

		if ( voice.IsValid() ) voice.Position = WorldPosition + Vector3.Up * EyeHeight;

		if ( !Dying && nextChatter && SomeoneNearby() )
		{
			Say( SpeechSounds );
			nextChatter = Random.Shared.Float( 8, 20 );
		}

		if ( !Renderer.IsValid() || !Renderer.Animation.IsValid ) return;
		Renderer.Animation.Parameters.Set( PedGraphLoader.Speed, Animation.MoveVelocity.WithZ( 0 ).Length );
		Renderer.Animation.Parameters.Set( PedGraphLoader.Dying, Dying );
		Renderer.Animation.Parameters.Set( PedGraphLoader.Seated, Seated );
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
			visual.LocalPosition = seated ? Vector3.Up * 6 : standingOffset;
		}

		foreach ( var collider in GameObject.GetComponentsInChildren<Collider>( true ) )
			collider.Enabled = !seated;
		if ( GetComponent<Rigidbody>( true ) is { } body ) body.Enabled = !seated;
	}

	bool SomeoneNearby() =>
		Scene.GetAllObjects( true ).Any( o => o.Tags.Has( "player" ) && o.WorldPosition.Distance( WorldPosition ) < ChatterRange );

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

	protected override BaseSchedule SelectSchedule()
	{
		var threat = attacker;
		attacker = null;
		if ( !threat.IsValid() ) return GetSchedule<WanderSchedule>();

		var flee = GetSchedule<FleeSchedule>();
		flee.Source = threat;
		return flee;
	}

	protected override void OnDamaged( IDamageable.DamageEvent e )
	{
		attacker = e.Instigator;
		Say( PainSounds );
		EndCurrentSchedule();
	}

	protected override bool BeginDeathSequence( IDamageable.DeathEvent death )
	{
		Dying = true;
		Say( PainSounds );
		finishDeath = PedGraphLoader.DeathSeconds;
		return true;
	}

	protected override GameObject CreateRagdoll() => null;
}

/// <summary>
/// entities/npcs/gtasa_&lt;ped&gt;.prefab: the ped model with its animation graph, walk speeds and voice.
/// </summary>
internal sealed class PedPrefabLoader( string model, string title, bool female ) : ResourceLoader<GtaSaMount>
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
			var visual = new GameObject( go, true, "Model" ) { LocalPosition = Vector3.Up * -mdl.Bounds.Mins.z };
			var renderer = visual.AddComponent<SkinnedModelRenderer>();
			renderer.Model = mdl;
			renderer.UseAnimGraph = true;

			var hull = new GameObject( go, true, "Collider" );
			hull.Tags.Add( "playercontroller" );
			var capsule = hull.AddComponent<CapsuleCollider>();
			capsule.Radius = 12;
			capsule.Start = Vector3.Up * 12;
			capsule.End = Vector3.Up * 60;

			var body = go.AddComponent<Rigidbody>();
			body.MotionEnabled = false;
			body.EnableImpactDamage = false;
			body.CollisionEventsEnabled = true;
			body.Locking = new PhysicsLock { Pitch = true, Roll = true };

			var agent = go.AddComponent<NavMeshAgent>();
			agent.Radius = 12;
			agent.Height = 70;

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
		}

		return prefab = builder.Create();
	}

	protected override void Shutdown() => PrefabBuilder.Destroy( prefab );
}
