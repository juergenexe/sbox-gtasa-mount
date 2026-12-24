namespace GtaSa;

/// <summary>
/// A GTA weapon on the engine's <see cref="BaseCombatWeapon"/>: the base fires, reloads and keeps ammo.
/// In first person, Sandbox's arms hold it: the closest Sandbox view model is used for its animations, with
/// its own gun hidden and the GTA one in its hand. In third person it sits in the holder's right hand.
/// The game's muzzle flash and sounds play on each shot.
/// </summary>
[Title( "GTA Weapon" ), Category( "Weapons" ), Icon( "sports_martial_arts" ), Hide]
public sealed class GtaWeapon : BaseCombatWeapon
{
	[Property] public Model GtaModel { get; set; }
	/// <summary>The game's name for the weapon (its model, e.g. "colt45"), for its HUD icon.</summary>
	[Property] public string GtaName { get; set; }
	/// <summary>The gun's muzzle flash, placed like the gun itself. Shown for a moment on each shot.</summary>
	[Property] public Model FlashModel { get; set; }
	/// <summary>Where the model sits on the holder's hand bone.</summary>
	[Property] public Transform Grip { get; set; } = global::Transform.Zero;
	/// <summary>Where the model floats in front of the camera when no Sandbox view model is available.</summary>
	[Property] public Transform ViewOffset { get; set; } = new( new Vector3( 18, -7, -8 ) );
	/// <summary>The Sandbox view model prefab whose arms and animations hold this weapon in first person.</summary>
	[Property] public string ViewModelPath { get; set; }

	[Property, Group( "Sounds" )] public List<string> ShotSounds { get; set; } = new();
	/// <summary>The echo that follows a shot.</summary>
	[Property, Group( "Sounds" )] public string TailSound { get; set; }
	[Property, Group( "Sounds" )] public string EmptySound { get; set; }
	/// <summary>Played in order through a reload: magazine out, magazine in.</summary>
	[Property, Group( "Sounds" )] public List<string> ReloadSounds { get; set; } = new();
	[Property, Group( "Sounds" )] public List<string> HitSounds { get; set; } = new();

	/// <summary>What the weapon does instead of firing bullets (grenade, molotov, rocket, flame, ...), or null.</summary>
	[Property] public string Special { get; set; }
	/// <summary>What a launcher fires (the game's missile); thrown weapons fly as their own model.</summary>
	[Property] public Model ProjectileModel { get; set; }

	const float FlashTime = 0.05f;
	readonly List<GameObject> _flashes = new();
	TimeUntil _flashOff;

	protected override void CreateWorldModel()
	{
		DestroyWorldModel();
		if ( !HolderRenderer.IsValid() || GtaModel is null ) return;

		var parent = HolderRenderer.GetBoneObject( HoldBone ) ?? GameObject;
		WorldModel = Attach( parent, "gta_world_model", null );
	}

	protected override void CreateViewModel()
	{
		if ( ViewModel.IsValid() || IsProxy || GtaModel is null ) return;

		if ( !string.IsNullOrEmpty( ViewModelPath ) && GameObject.GetPrefab( ViewModelPath ) is { } arms )
		{
			ViewModelPrefab = arms;
			base.CreateViewModel();
			if ( ViewModel.IsValid() && DressViewModel( ViewModel ) ) return;
			DestroyViewModel();
		}

		var root = new GameObject( GameObject, false, "gta_view_model" );
		root.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved | GameObjectFlags.Absolute;
		root.Tags.Add( "firstperson", "viewmodel" );
		var model = Attach( root, "model", r => { r.RenderOptions.Game = false; r.RenderOptions.Overlay = true; } );
		model.LocalTransform = ViewOffset;
		root.Enabled = true;
		ViewModel = root;
	}

	/// <summary>
	/// Hides the Sandbox gun in a cloned view model and puts the GTA one in the arms' right hand. The hidden gun
	/// keeps animating, so the arms still aim, recoil and reload.
	/// </summary>
	bool DressViewModel( GameObject root )
	{
		var renderers = root.GetComponentsInChildren<SkinnedModelRenderer>( true ).ToList();
		var gun = renderers.FirstOrDefault( r => r.BoneMergeTarget is null );
		if ( gun?.Model is null ) return false;

		// Fists: the arms are the whole view model, there's no gun to swap.
		if ( !renderers.Any( r => r.BoneMergeTarget == gun ) ) return true;

		// The Sandbox gun is skinned to weapon_root, which recoils and moves through reloads: the GTA gun rides on it,
		// lined up with where the Sandbox gun sits in its rest pose. Both point their barrels along +x there.
		var model = gun.Model;
		var boneName = model.Bones.HasBone( "weapon_root" ) ? "weapon_root" : null;
		var bone = boneName is null ? gun.GameObject : root.GetAllObjects( true ).FirstOrDefault( g => g.Name == boneName ) ?? gun.GetBoneObject( boneName ) ?? gun.GameObject;
		var boneBind = boneName is null || bone == gun.GameObject ? global::Transform.Zero : model.GetBoneTransform( boneName );

		var target = model.Bounds;
		var ours = Rotate( GtaModel.Bounds, Grip.Rotation );
		var placement = new Transform( new Vector3( target.Maxs.x - ours.Maxs.x, target.Center.y - ours.Center.y, target.Center.z - ours.Center.z ), Grip.Rotation );

		var options = gun.RenderOptions;
		var attached = Attach( bone, "gta_view_gun", r => { r.RenderOptions.Game = options.Game; r.RenderOptions.Overlay = options.Overlay; } );
		attached.LocalTransform = boneBind.ToLocal( placement );
		gun.RenderOptions.Game = false;
		gun.RenderOptions.Overlay = false;

		// The game's reload sounds play from the weapon instead. Sandbox's ViewModel lives in the game's own
		// assembly, out of a mount's reach, so its settings are cleared by name.
		if ( root.Components.GetAll<Component>().FirstOrDefault( c => c.GetType().Name == "ViewModel" ) is { } vm )
		{
			var type = TypeLibrary.GetType( vm.GetType() );
			foreach ( var name in new[] { "ReloadSoundEvents", "IncrementalReloadSoundEvents", "IncrementalReloadStartSounds", "IncrementalReloadFinishSounds" } )
				(type?.GetProperty( name )?.GetValue( vm ) as System.Collections.IList)?.Clear();
			type?.GetProperty( "IsIncremental" )?.SetValue( vm, false );
		}

		return true;
	}

	static BBox Rotate( BBox box, Rotation rotation ) => BBox.FromPoints( box.Corners.Select( c => rotation * c ) );

	/// <summary>The GTA gun and its hidden flash under a hand bone.</summary>
	GameObject Attach( GameObject parent, string name, Action<ModelRenderer> setup )
	{
		var go = new GameObject( parent, false, name );
		go.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved;
		go.LocalTransform = Grip;

		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = GtaModel;
		renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
		setup?.Invoke( renderer );

		if ( FlashModel is not null )
		{
			var flash = new GameObject( go, false, "flash" );
			flash.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved;
			var fr = flash.AddComponent<ModelRenderer>();
			fr.Model = FlashModel;
			fr.RenderType = ModelRenderer.ShadowRenderType.Off;
			setup?.Invoke( fr );
			_flashes.RemoveAll( f => !f.IsValid() );
			_flashes.Add( flash );
		}

		go.Enabled = true;
		return go;
	}

	/// <summary>Gunfire is heard by NPCs, so peds run from it; a melee swing only carries a short way.</summary>
	public override void PrimaryAttack()
	{
		if ( !string.IsNullOrEmpty( Special ) )
		{
			SpecialAttack();
			return;
		}

		base.PrimaryAttack();
		Alarm( UsesAmmo ? 3000f : 300f );
	}

	void Alarm( float radius )
	{
		var npcs = Scene.GetSystem<Sandbox.Npcs.NpcSystem>();
		npcs?.EmitStimulus( Sandbox.Npcs.StimulusKinds.Gunshot, WorldPosition, GameObject.Root, radius: radius, lifetime: 1.5f );
	}

	/// <summary>Satchel charges: the second button sets off the ones you've thrown, like the game's detonator.</summary>
	public override void SecondaryAttack()
	{
		if ( Special == "satchel" ) GtaProjectile.Detonate( Scene, GameObject.Root );
		else base.SecondaryAttack();
	}

	/// <summary>Where the holder is aiming: what the aim ray hits, or far along it.</summary>
	Vector3 AimPoint( out Vector3 from )
	{
		var ray = AimRay;
		from = WorldModel.IsValid() ? WorldModel.WorldPosition : ray.Position + ray.Forward * 30;
		var tr = Scene.Trace.Ray( ray.Position, ray.Position + ray.Forward * 8000 ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger", "debris" ).Run();
		// Too close (the holder's own shoulder, a wall in the face): straight along the ray instead.
		return tr.Hit && tr.Distance > 120 ? tr.HitPosition : ray.Position + ray.Forward * 8000;
	}

	void SpecialAttack()
	{
		TakePrimaryAmmo( 1 );
		var target = AimPoint( out var from );
		var direction = (target - from).Normal;
		var attacker = GameObject.Root;
		var holder = attacker.GetComponent<Rigidbody>()?.Velocity ?? Vector3.Zero;

		switch ( Special )
		{
			case "grenade" or "teargas" or "molotov" or "satchel":
			{
				var kind = Special switch
				{
					"teargas" => GtaProjectile.Kinds.Teargas,
					"molotov" => GtaProjectile.Kinds.Molotov,
					"satchel" => GtaProjectile.Kinds.Satchel,
					_ => GtaProjectile.Kinds.Grenade,
				};
				// Lobbed: harder the higher you aim, like the game's throw.
				var up = Vector3.Up * (220 + MathF.Max( 0, direction.z ) * 300);
				GtaProjectile.Launch( kind, GtaModel, from + direction * 20 + Vector3.Up * 10, direction.WithZ( direction.z * 0.6f ) * 950 + up + holder * 0.5f, attacker );
				Effects( from, null );
				break;
			}

			case "rocket" or "heatseek":
			{
				var rocket = GtaProjectile.Launch( Special == "heatseek" ? GtaProjectile.Kinds.Heatseeker : GtaProjectile.Kinds.Rocket,
					ProjectileModel ?? GtaModel, from + direction * 60, direction * 1600, attacker );
				if ( Special == "heatseek" ) rocket.Homing = HeatTarget( from, direction );
				Effects( from, null );
				Alarm( 3000 );
				break;
			}

			case "flame":
			{
				var tr = Scene.Trace.Ray( from, from + direction * 450 ).IgnoreGameObjectHierarchy( attacker ).WithoutTags( "trigger", "debris" ).Run();
				var end = tr.Hit ? tr.HitPosition : tr.EndPosition;
				if ( tr.Hit && tr.GameObject.IsValid() ) GtaFire.Ignite( tr.GameObject.Root, attacker );
				// Where the stream hits the ground, the ground burns for a moment.
				if ( tr.Hit && tr.Normal.z > 0.6f && sinceGroundFire > 0.6f )
				{
					sinceGroundFire = 0;
					GtaFire.Start( end, attacker, 50, 3 );
				}
				Effects( from, end );
				Alarm( 1500 );
				break;
			}

			case "extinguisher":
			{
				var tr = Scene.Trace.Ray( from, from + direction * 350 ).IgnoreGameObjectHierarchy( attacker ).WithoutTags( "trigger", "debris" ).Run();
				GtaFire.Extinguish( Scene, tr.Hit ? tr.HitPosition : tr.EndPosition, 100 );
				Effects( from, tr.Hit ? tr.HitPosition : tr.EndPosition );
				break;
			}

			case "spraycan":
			{
				// Spray in the face: it stings a little.
				var tr = Scene.Trace.Ray( from, from + direction * 150 ).IgnoreGameObjectHierarchy( attacker ).WithoutTags( "trigger", "debris" ).Run();
				if ( tr.Hit && tr.GameObject.IsValid() && tr.GameObject.Root.GetComponent<GtaPed>() is { } ped )
					foreach ( var victim in ped.Components.GetAll<Component.IDamageable>().ToList() )
						victim.OnDamage( new DamageInfo( 1, attacker, GameObject ) { Position = tr.HitPosition, Tags = { "gas" } } );
				Effects( from, tr.Hit ? tr.HitPosition : tr.EndPosition );
				break;
			}
		}
	}

	TimeSince sinceGroundFire;

	/// <summary>A heat seeker locks on to the vehicle closest to where it's pointed.</summary>
	GameObject HeatTarget( Vector3 from, Vector3 direction ) => Scene.GetAllComponents<GtaCarDamage>()
		.Select( c => c.GameObject )
		.Where( g => g.WorldPosition.Distance( from ) < 6000 && Vector3.Dot( (g.WorldPosition - from).Normal, direction ) > 0.9f )
		.OrderByDescending( g => Vector3.Dot( (g.WorldPosition - from).Normal, direction ) )
		.FirstOrDefault();

	/// <summary>The sound (and for sprays, the stream) of a special attack, everywhere.</summary>
	[Rpc.Broadcast]
	void Effects( Vector3 from, Vector3? to )
	{
		if ( ShotSounds.Count > 0 ) Play( ShotSounds, from );
		// No sound of the game's own picked out for these yet: Sandbox's launcher and grenade pin.
		else if ( (Special is "rocket" or "heatseek" ? "weapons/rpg/sounds/rpg_shoot.sound" : to is null ? "weapons/grenade/sounds/grenade_pin_pull.sound" : null) is { } fallback )
		{
			var sound = Sound.Play( fallback, from );
			if ( sound.IsValid() ) sound.Volume = 0.8f;
		}
		if ( to is not { } end ) return;

		if ( Special == "flame" )
		{
			// A run of flame along the stream: the engine's fire, briefly, at points from the nozzle out.
			for ( var i = 1; i <= 3; i++ )
				GtaBlast.Flame( Scene, Vector3.Lerp( from, end, i / 3f + Random.Shared.Float( -0.1f, 0.1f ) ) );
		}
		else
		{
			GtaBlast.Smoke( Scene, Vector3.Lerp( from, end, 0.7f ), 0.25f );
		}
	}

	protected override void OnShootEffects( ShotEffect shot )
	{
		base.OnShootEffects( shot );

		var at = shot.Origin ?? WorldPosition;
		Play( ShotSounds, at );
		if ( UsesAmmo )
		{
			Play( TailSound, at, 0.6f );
			ShowFlash();
		}
		else if ( shot.Hit )
		{
			Play( HitSounds, shot.HitPosition );
		}
	}

	public override void DryFire()
	{
		base.DryFire();
		Play( EmptySound, WorldPosition );
	}

	protected override void OnReloadStarted()
	{
		base.OnReloadStarted();
		_ = PlayReloadSounds();
	}

	async Task PlayReloadSounds()
	{
		for ( var i = 0; i < ReloadSounds.Count && IsReloading; i++ )
		{
			Play( ReloadSounds[i], WorldPosition );
			await Task.DelaySeconds( ReloadTime * 0.55f );
		}
	}

	void ShowFlash()
	{
		_flashes.RemoveAll( f => !f.IsValid() );
		if ( _flashes.Count == 0 ) return;

		// Spin it about the barrel so each shot looks a little different, like the game.
		var spin = Rotation.FromAxis( Vector3.Forward, Random.Shared.Float( 0, 360 ) );
		foreach ( var flash in _flashes )
		{
			if ( flash.Components.Get<ModelRenderer>() is { } r && r.Model is not null )
			{
				var centre = r.Model.Bounds.Center;
				flash.LocalTransform = new Transform( centre - spin * centre, spin );
			}
			flash.Enabled = true;
		}
		_flashOff = FlashTime;
	}

	static void Play( List<string> paths, Vector3 position, float volume = 1 )
	{
		if ( paths is { Count: > 0 } ) Play( Random.Shared.FromList( paths ), position, volume );
	}

	static void Play( string path, Vector3 position, float volume = 1 )
	{
		if ( string.IsNullOrEmpty( path ) || SoundFile.Load( path ) is not { } file ) return;
		var handle = Sound.PlayFile( file );
		if ( !handle.IsValid() ) return;
		handle.Position = position;
		handle.Volume = volume;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		// The pickup model on the weapon itself only shows while it's lying in the world.
		if ( GetComponent<ModelRenderer>( true ) is { } loose ) loose.Enabled = !IsHeld;

		if ( _flashOff && _flashes.Count > 0 )
			foreach ( var flash in _flashes )
				if ( flash.IsValid() && flash.Enabled ) flash.Enabled = false;
	}
}

/// <summary>
/// The game's own weapon sounds, from the GENRL weapons bank: shots, echo tails, empty clicks, reloads and hits.
/// Numbers are the sounds' places in the bank.
/// </summary>
internal sealed record GtaWeaponSounds( int[] Shots, int Tail = -1, int Empty = -1, int[] Reload = null, int[] Hits = null )
{
	public const int Bank = 136;

	static readonly int[] PistolReload = [55, 66], SmgReload = [84, 85], RifleReload = [31, 32];

	static readonly Dictionary<string, GtaWeaponSounds> ByModel = new()
	{
		["colt45"] = new( [0, 1], 2, 29, PistolReload ),
		["silenced"] = new( [24, 25], -1, 76, PistolReload ),
		["desert_eagle"] = new( [6, 7], 8, 52, [55, 51] ),
		["chromegun"] = new( [21, 22], 23, 73, [71, 72] ),
		["sawnoff"] = new( [21, 22], 23, 73, [69, 70] ),
		["shotgspa"] = new( [21, 22], 23, 73, [71, 72] ),
		["micro_uzi"] = new( [17, 18], 2, 29, SmgReload ),
		["tec9"] = new( [17, 18], 2, 29, SmgReload ),
		["mp5lng"] = new( [17, 18], 2, 29, SmgReload ),
		["ak47"] = new( [3, 4], 5, 33, RifleReload ),
		["m4"] = new( [3, 4], 5, 33, RifleReload ),
		["cuntgun"] = new( [26, 27], 5, 33, RifleReload ),
		["sniper"] = new( [26, 27], 5, 33, RifleReload ),
		["minigun"] = new( [11, 12], 13, 14 ),

		["brassknuckle"] = new( [87], Hits: [58, 36, 37, 38, 39] ),
		["golfclub"] = new( [86], Hits: [48] ),
		["nitestick"] = new( [86], Hits: [48] ),
		["knifecur"] = new( [88], Hits: [81, 57] ),
		["bat"] = new( [86], Hits: [35] ),
		["shovel"] = new( [88], Hits: [75] ),
		["poolcue"] = new( [86], Hits: [67] ),
		["katana"] = new( [88], Hits: [56] ),
		["chnsaw"] = new( [88], Hits: [57] ),
		["gun_dildo1"] = new( [86], Hits: [48] ),
		["gun_dildo2"] = new( [86], Hits: [48] ),
		["gun_vibe1"] = new( [86], Hits: [48] ),
		["gun_vibe2"] = new( [86], Hits: [48] ),
		["flowera"] = new( [86], Hits: [48] ),
		["gun_cane"] = new( [86], Hits: [48] ),

		// Thrown: the whoosh of the throw.
		["grenade"] = new( [88] ),
		["teargas"] = new( [88] ),
		["molotov"] = new( [88] ),
		["satchel"] = new( [88] ),

		// Streams, repeated while the trigger's held: the flame's roar, the extinguisher's rush, the can's hiss.
		["flame"] = new( [10] ),
		["fire_ex"] = new( [9] ),
		["spraycan"] = new( [28] ),
	};

	/// <summary>One of a weapon's shot sounds, or null.</summary>
	public static string Shot( string model ) =>
		ByModel.TryGetValue( model ?? "", out var s ) && s.Shots.Length > 0 ? VehicleSoundBanks.Path( Bank, Random.Shared.FromArray( s.Shots ) ) : null;

	public static void Apply( GtaWeapon weapon, string model )
	{
		if ( !ByModel.TryGetValue( model, out var s ) ) return;
		static string P( int i ) => i < 0 ? null : VehicleSoundBanks.Path( Bank, i );
		weapon.ShotSounds = s.Shots.Select( P ).ToList();
		weapon.TailSound = P( s.Tail );
		weapon.EmptySound = P( s.Empty );
		weapon.ReloadSounds = (s.Reload ?? []).Select( P ).ToList();
		weapon.HitSounds = (s.Hits ?? []).Select( P ).ToList();
	}
}

/// <summary>How each GTA weapon model behaves. Stats are tuned to feel like the game, not read from it.</summary>
internal sealed record GtaWeaponStats( string Model, string Title, string Hold, float Damage, int Pellets, float Delay, int Clip, bool Automatic, float Range, float Reload, string Special = null )
{
	public bool Melee => Clip == 0 && Special is null;

	/// <summary>Thrown by hand, one at a time, with no clip: grenades, tear gas, molotovs, satchel charges.</summary>
	public bool Thrown => Special is "grenade" or "teargas" or "molotov" or "satchel";

	/// <summary>The Sandbox view model whose arms hold this weapon in first person.</summary>
	public string ViewModel => Model switch
	{
		"brassknuckle" => "weapons/fists/fists_vm.prefab",
		"silenced" => "weapons/usp/usp_vm.prefab",
		"cuntgun" or "sniper" => "weapons/sniper/sniper_vm.prefab",
		"rocketla" or "heatseek" => "weapons/rpg/rpg_vm.prefab",
		_ when Thrown => "weapons/grenade/grenade_vm.prefab",
		_ => Hold switch
		{
			"pistol" => "weapons/colt1911/colt1911_vm.prefab",
			"shotgun" => "weapons/shotgun/shotgun_vm.prefab",
			"smg" => "weapons/mp5/mp5_vm.prefab",
			"rifle" => "weapons/m4a1/m4a1_vm.prefab",
			_ => "weapons/crowbar/crowbar_vm.prefab",
		},
	};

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
		new( "gun_dildo1", "Purple Dildo", "melee", 8, 1, 0.6f, 0, false, 64, 0 ),
		new( "gun_dildo2", "Dildo", "melee", 8, 1, 0.6f, 0, false, 64, 0 ),
		new( "gun_vibe1", "Vibrator", "melee", 8, 1, 0.6f, 0, false, 64, 0 ),
		new( "gun_vibe2", "Silver Vibrator", "melee", 8, 1, 0.6f, 0, false, 64, 0 ),
		new( "flowera", "Flowers", "melee", 4, 1, 0.6f, 0, false, 64, 0 ),
		new( "gun_cane", "Cane", "melee", 12, 1, 0.7f, 0, false, 72, 0 ),

		// Thrown: Clip is how many you get.
		new( "grenade", "Grenade", "thrown", 0, 1, 1.0f, 8, false, 0, 0, "grenade" ),
		new( "teargas", "Tear Gas", "thrown", 0, 1, 1.0f, 8, false, 0, 0, "teargas" ),
		new( "molotov", "Molotov Cocktail", "thrown", 0, 1, 1.0f, 8, false, 0, 0, "molotov" ),
		new( "satchel", "Satchel Charge", "thrown", 0, 1, 1.0f, 5, false, 0, 0, "satchel" ),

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

		new( "rocketla", "Rocket Launcher", "rifle", 0, 1, 1.0f, 1, false, 0, 2.5f, "rocket" ),
		new( "heatseek", "Heat-Seeking Rocket Launcher", "rifle", 0, 1, 1.0f, 1, false, 0, 2.5f, "heatseek" ),
		new( "flame", "Flamethrower", "rifle", 0, 1, 0.08f, 500, true, 0, 3f, "flame" ),
		new( "fire_ex", "Fire Extinguisher", "rifle", 0, 1, 0.08f, 500, true, 0, 3f, "extinguisher" ),
		new( "spraycan", "Spraycan", "pistol", 0, 1, 0.08f, 500, true, 0, 2f, "spraycan" ),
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

		var flashRef = stats.Melee ? null : Host.GetByPath( GtaSaMount.ResourcePath( $"weapons/{stats.Model}_flash", ".vmdl" ) );
		var flash = flashRef is null ? null : await flashRef.GetOrCreate() as Model;
		if ( flash is { IsError: true } ) flash = null;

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
			weapon.GtaName = stats.Model;
			weapon.Special = stats.Special;
			// Rockets fly as the game's missile model; anything thrown flies as itself.
			if ( stats.Special is "rocket" or "heatseek" )
				weapon.ProjectileModel = await Host.GetByPath( GtaSaMount.ResourcePath( "weapons/missile", ".vmdl" ) )?.GetOrCreate() as Model;
			weapon.DisplayName = stats.Title;
			weapon.HoldType = stats.Hold;
			weapon.HoldBone = "hold_r";
			// GTA weapon models lie along the game's X axis, which is s&box's -Y: turn the barrel forward.
			weapon.Grip = new Transform( Vector3.Zero, Rotation.FromYaw( 90 ) );
			weapon.ViewOffset = new Transform( new Vector3( 18, -7, -8 ), Rotation.FromYaw( 90 ) );
			weapon.ViewModelPath = stats.ViewModel;
			weapon.FlashModel = flash;
			GtaWeaponSounds.Apply( weapon, stats.Model );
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
			else if ( stats.Thrown )
			{
				weapon.UsesAmmo = true;
				weapon.UsesClips = false;
				weapon.StartingAmmo = stats.Clip;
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
