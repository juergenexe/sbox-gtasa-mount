namespace GtaSa;

/// <summary>
/// A GTA weapon on the engine's <see cref="BaseCombatWeapon"/>: the base fires, reloads and keeps ammo.
/// GTA has no first-person view models, so the world model is drawn in front of the camera instead,
/// and held in the right hand in third person.
/// </summary>
[Title( "GTA Weapon" ), Category( "Weapons" ), Icon( "sports_martial_arts" ), Hide]
public sealed class GtaWeapon : BaseCombatWeapon
{
	[Property] public Model GtaModel { get; set; }
	/// <summary>Where the model sits on the holder's hand bone.</summary>
	[Property] public Transform Grip { get; set; } = global::Transform.Zero;
	/// <summary>Where the model sits in front of the first-person camera.</summary>
	[Property] public Transform ViewOffset { get; set; } = new( new Vector3( 18, -7, -8 ) );

	protected override void CreateWorldModel()
	{
		DestroyWorldModel();
		if ( !HolderRenderer.IsValid() || GtaModel is null ) return;

		var parent = HolderRenderer.GetBoneObject( HoldBone ) ?? GameObject;
		var go = new GameObject( parent, false, "gta_world_model" );
		go.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved;
		go.LocalTransform = Grip;
		go.AddComponent<ModelRenderer>().Model = GtaModel;
		go.Enabled = true;
		WorldModel = go;
	}

	protected override void CreateViewModel()
	{
		if ( ViewModel.IsValid() || IsProxy || GtaModel is null ) return;

		var root = new GameObject( GameObject, false, "gta_view_model" );
		root.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved | GameObjectFlags.Absolute;
		root.Tags.Add( "firstperson", "viewmodel" );

		var model = new GameObject( root, true, "model" ) { LocalTransform = ViewOffset };
		var renderer = model.AddComponent<ModelRenderer>();
		renderer.Model = GtaModel;
		renderer.RenderOptions.Game = false;
		renderer.RenderOptions.Overlay = true;
		renderer.RenderType = ModelRenderer.ShadowRenderType.Off;

		root.Enabled = true;
		ViewModel = root;
	}

	/// <summary>Gunfire is heard by NPCs, so peds run from it; a melee swing only carries a short way.</summary>
	public override void PrimaryAttack()
	{
		base.PrimaryAttack();
		var npcs = Scene.GetSystem<Sandbox.Npcs.NpcSystem>();
		npcs?.EmitStimulus( Sandbox.Npcs.StimulusKinds.Gunshot, WorldPosition, GameObject.Root, radius: UsesAmmo ? 3000f : 300f, lifetime: 1.5f );
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		// The pickup model on the weapon itself only shows while it's lying in the world.
		if ( GetComponent<ModelRenderer>( true ) is { } loose ) loose.Enabled = !IsHeld;
	}
}

/// <summary>How each GTA weapon model behaves. Stats are tuned to feel like the game, not read from it.</summary>
internal sealed record GtaWeaponStats( string Model, string Title, string Hold, float Damage, int Pellets, float Delay, int Clip, bool Automatic, float Range, float Reload )
{
	public bool Melee => Clip == 0;

	public static readonly GtaWeaponStats[] All =
	[
		new( "brassknuckle", "Brass Knuckles", "fists", 15, 1, 0.45f, 0, false, 64, 0 ),
		new( "golfclub", "Golf Club", "melee", 22, 1, 0.8f, 0, false, 72, 0 ),
		new( "nitestick", "Nightstick", "melee", 20, 1, 0.7f, 0, false, 72, 0 ),
		new( "knifecur", "Knife", "melee", 35, 1, 0.5f, 0, false, 60, 0 ),
		new( "bat", "Baseball Bat", "melee", 25, 1, 0.8f, 0, false, 72, 0 ),
		new( "shovel", "Shovel", "melee", 25, 1, 0.9f, 0, false, 72, 0 ),
		new( "poolcue", "Pool Cue", "melee", 20, 1, 0.8f, 0, false, 80, 0 ),
		new( "katana", "Katana", "melee", 50, 1, 0.7f, 0, false, 80, 0 ),
		new( "chnsaw", "Chainsaw", "melee", 12, 1, 0.08f, 0, true, 64, 0 ),

		new( "colt45", "9mm", "pistol", 25, 1, 0.3f, 17, false, 3000, 1.2f ),
		new( "silenced", "Silenced 9mm", "pistol", 40, 1, 0.35f, 17, false, 3000, 1.2f ),
		new( "desert_eagle", "Desert Eagle", "pistol", 70, 1, 0.6f, 7, false, 4000, 1.4f ),

		new( "chromegun", "Shotgun", "shotgun", 12, 8, 1.0f, 8, false, 1500, 2.5f ),
		new( "sawnoff", "Sawn-off Shotgun", "shotgun", 12, 8, 0.3f, 2, false, 1000, 1.5f ),
		new( "shotgspa", "Combat Shotgun", "shotgun", 12, 8, 0.35f, 7, false, 1500, 2f ),

		new( "micro_uzi", "Micro SMG", "smg", 20, 1, 0.07f, 50, true, 2500, 1.4f ),
		new( "mp5lng", "SMG", "smg", 25, 1, 0.09f, 30, true, 3000, 1.6f ),
		new( "tec9", "Tec-9", "smg", 20, 1, 0.07f, 50, true, 2500, 1.4f ),

		new( "ak47", "AK-47", "rifle", 30, 1, 0.1f, 30, true, 6000, 2f ),
		new( "m4", "M4", "rifle", 30, 1, 0.09f, 50, true, 6000, 2f ),
		new( "cuntgun", "Country Rifle", "rifle", 75, 1, 1.0f, 1, false, 8000, 1f ),
		new( "sniper", "Sniper Rifle", "rifle", 125, 1, 1.2f, 1, false, 12000, 1.2f ),
		new( "minigun", "Minigun", "rifle", 40, 1, 0.05f, 500, true, 5000, 3f ),
	];
}

/// <summary>entities/weapons/gtasa_&lt;weapon&gt;.prefab: a pickup that gives the weapon.</summary>
internal sealed class WeaponPrefabLoader( GtaWeaponStats stats ) : ResourceLoader<GtaSaMount>
{
	PrefabFile prefab;

	protected override async Task<object> LoadAsync()
	{
		var modelPath = GtaSaMount.ResourcePath( $"weapons/{stats.Model}", ".vmdl" );
		var model = await Host.GetByPath( modelPath ).GetOrCreate() as Model;
		if ( model is null || model.IsError ) return null;

		var builder = new PrefabBuilder().WithName( Path )
			.WithMetadata( "Title", stats.Title )
			.WithMetadata( "Group", Host.Title )
			.WithMetadata( "PreviewModel", modelPath );

		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;

			var go = new GameObject( true, stats.Title ) { NetworkMode = NetworkMode.Object };
			go.Tags.Add( "removable" );
			go.Tags.Add( "nocollide_props" );

			go.AddComponent<ModelRenderer>().Model = model;
			var box = go.AddComponent<BoxCollider>();
			box.Scale = model.Bounds.Size;
			box.Center = model.Bounds.Center;
			go.AddComponent<Rigidbody>();

			var weapon = go.AddComponent<GtaWeapon>();
			weapon.GtaModel = model;
			weapon.DisplayName = stats.Title;
			weapon.HoldType = stats.Hold;
			weapon.HoldBone = "hold_r";
			// GTA weapon models lie along the game's X axis, which is s&box's -Y: turn the barrel forward.
			weapon.Grip = new Transform( Vector3.Zero, Rotation.FromYaw( 90 ) );
			weapon.ViewOffset = new Transform( new Vector3( 18, -7, -8 ), Rotation.FromYaw( 90 ) );
			weapon.PrimaryDelay = stats.Delay;
			weapon.PrimaryAutomatic = stats.Automatic;
			weapon.Ballistics = new BaseCombatWeapon.BallisticConfig
			{
				Damage = stats.Damage,
				Pellets = stats.Pellets,
				Range = stats.Range,
				Force = stats.Damage * 4,
			};

			if ( stats.Melee )
			{
				weapon.UsesAmmo = false;
				weapon.UsesClips = false;
			}
			else
			{
				weapon.UsesAmmo = true;
				weapon.UsesClips = true;
				weapon.ClipMaxSize = stats.Clip;
				weapon.ReloadTime = stats.Reload;
				weapon.StartingAmmo = stats.Clip * 4;
			}
		}

		return prefab = builder.Create();
	}

	protected override void Shutdown() => PrefabBuilder.Destroy( prefab );
}
