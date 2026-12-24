using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// The map's loose props, the ones data/object.dat gives a weight: lamp posts, fences, bins, signs, barriers,
/// benches, doors. They're left out of the merged map chunks and placed one by one near the player instead,
/// fixed in place until something hits them hard enough, as in the game.
///
/// Each player places the props round themselves on their own machine.
/// </summary>
[Title( "GTA Props" ), Category( "GTA San Andreas" ), Icon( "fence" )]
public sealed class GtaProps : Component
{
	/// <summary>Which map's props (la, sf, vegas, country, or empty for all).</summary>
	[Property] public string Region { get; set; }

	const float Cell = 50; // metres
	const float ShowWithin = 140, HideBeyond = 180;

	GtaSaMount mount;
	Dictionary<(int, int), List<(IplInstance Inst, IdeFile.ModelDef Def)>> cells;
	readonly Dictionary<(int, int), List<GameObject>> shown = new();
	TimeSince sinceCheck;

	protected override void OnStart()
	{
		mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		if ( mount is null ) return;
		cells = mount.Placements( string.IsNullOrEmpty( Region ) ? null : Region )
			.Where( p => p.Def.Time is null && mount.Breakable( p.Def.Model ) is not null )
			.GroupBy( p => ((int)MathF.Floor( p.Inst.Position.X / Cell ), (int)MathF.Floor( p.Inst.Position.Y / Cell )) )
			.ToDictionary( g => g.Key, g => g.ToList() );
		Log.Info( $"[gtasa] {cells.Values.Sum( c => c.Count )} loose props" );
	}

	protected override void OnUpdate()
	{
		if ( cells is null || sinceCheck < 0.5f || Scene.Camera is not { } camera ) return;
		sinceCheck = 0;

		var p = camera.WorldPosition;
		var gx = -p.y / GtaConvert.Scale;
		var gy = p.x / GtaConvert.Scale;

		// Out of range: gone, unless something's knocked it about (then it stays where it ended up).
		foreach ( var key in shown.Keys.ToList() )
		{
			var centreX = (key.Item1 + 0.5f) * Cell;
			var centreY = (key.Item2 + 0.5f) * Cell;
			if ( MathF.Abs( centreX - gx ) < HideBeyond && MathF.Abs( centreY - gy ) < HideBeyond ) continue;
			foreach ( var go in shown[key] )
				if ( go.IsValid() && go.GetComponent<GtaBreakable>() is not { Loose: true } ) go.Destroy();
			shown.Remove( key );
		}

		var reach = (int)MathF.Ceiling( ShowWithin / Cell );
		var cx = (int)MathF.Floor( gx / Cell );
		var cy = (int)MathF.Floor( gy / Cell );
		var made = 0;
		for ( var x = cx - reach; x <= cx + reach && made < 4; x++ )
			for ( var y = cy - reach; y <= cy + reach && made < 4; y++ )
			{
				if ( shown.ContainsKey( (x, y) ) || !cells.TryGetValue( (x, y), out var list ) ) continue;
				shown[(x, y)] = list.Select( i => Create( GameObject, mount, i.Inst, i.Def ) ).Where( g => g is not null ).ToList();
				made++; // a few cells a check, so walking about never hitches
			}
	}

	protected override void OnDestroy()
	{
		foreach ( var list in shown.Values )
			foreach ( var go in list )
				if ( go.IsValid() ) go.Destroy();
		shown.Clear();
	}

	/// <summary>One prop where the map puts it, fixed until it's knocked loose.</summary>
	internal static GameObject Create( GameObject parent, GtaSaMount mount, IplInstance inst, IdeFile.ModelDef def )
	{
		if ( mount.Breakable( def.Model ) is not { } physics || mount.ModelPath( def.Model ) is not { } path ) return null;
		if ( Model.Load( path ) is not { IsError: false } model ) return null;

		var go = new GameObject( parent, true, def.Model );
		go.Flags |= GameObjectFlags.NotNetworked;
		go.WorldPosition = GtaConvert.Position( inst.Position );
		go.WorldRotation = GtaConvert.Rotation( inst.Rotation );
		go.AddComponent<ModelRenderer>().Model = model;
		var collider = go.AddComponent<ModelCollider>();
		collider.Model = model;
		var breakable = go.AddComponent<GtaBreakable>();
		breakable.Mass = physics.Mass;
		breakable.Uproot = physics.Uproot;
		breakable.Door = physics.Response is 6 or 7;
		breakable.Smash = physics.DamageEffect >= 200;
		return go;
	}
}

/// <summary>
/// A prop that stays put until something hits it hard enough (its uproot strength from object.dat, against the
/// hitter's weight and speed), a blast goes off nearby or enough bullets go in; then it's a physics object that
/// falls over, flies or rolls. A door swings on its hinge instead.
/// </summary>
public sealed class GtaBreakable : Component, Component.ICollisionListener, Component.IDamageable
{
	[Property] public float Mass { get; set; } = 50;
	[Property] public float Uproot { get; set; }
	[Property] public bool Door { get; set; }
	/// <summary>Breaks apart rather than uprooting (fence panels): only a car at speed or a blast does it.</summary>
	[Property] public bool Smash { get; set; }

	/// <summary>The game marks props that never uproot with a huge strength.</summary>
	bool Fixed => Uproot >= 9999;

	/// <summary>Knocked loose: a physics object now.</summary>
	public bool Loose { get; private set; }

	float damage;
	TimeSince sinceCheck;

	/// <summary>
	/// Doors swing open away from anyone walking (or driving) into them and fall shut again a moment after,
	/// turning about their origin, where the game puts the hinge.
	/// </summary>
	protected override void OnFixedUpdate()
	{
		if ( !Door ) return;
		closed ??= LocalRotation;
		if ( sinceCheck > 0.1f && GetComponent<ModelRenderer>() is { } renderer )
		{
			sinceCheck = 0;
			var box = renderer.Bounds.Grow( 16 );
			foreach ( var player in Scene.GetAllComponents<PlayerController>() )
			{
				var at = player.WorldPosition + Vector3.Up * 40;
				if ( !box.Contains( at ) ) continue;
				var velocity = player.Body?.Velocity ?? Vector3.Zero;
				// Away from where they're coming from: which side of the door they're on, against its facing.
				var push = velocity.Length > 20 ? velocity : (renderer.Bounds.Center - at);
				var side = Vector3.Dot( push, WorldRotation.Right ) > 0 ? -1 : 1;
				if ( swingTarget == 0 ) swingTarget = 95 * side;
				sinceTouched = 0;
			}
		}
		if ( sinceTouched > 2.5f ) swingTarget = 0;
		swing = MathX.Approach( swing, swingTarget, Time.Delta * (swingTarget == 0 ? 120 : 300) );
		LocalRotation = closed.Value * Rotation.FromYaw( swing );
	}

	Rotation? closed;
	float swing, swingTarget;
	TimeSince sinceTouched;

	void ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( Loose || Door ) return;
		var other = collision.Other.Body;
		if ( other is null || !other.MotionEnabled ) return;

		var speed = other.Velocity.Length / GtaConvert.Scale; // metres a second
		var push = speed * other.Mass;

		// Doors give to anyone; loose barriers and the like to a shove; posts and fences to a car.
		var needed = Fixed ? (Smash ? 9000 : float.MaxValue) : MathF.Max( Uproot, 2 ) * 40;
		if ( push > needed )
			Free( other.Velocity * 0.6f, collision.Contact.Point );
	}

	void IDamageable.OnDamage( in DamageInfo info )
	{
		if ( Loose ) return;
		var blast = info.Tags.Has( "explosion" ) || info.Tags.Has( "blast" );
		damage += info.Damage * (blast ? 10 : 1);
		if ( damage < (Fixed ? (Smash ? 150 : float.MaxValue) : MathF.Max( 30, Uproot * 0.5f )) ) return;
		var away = (WorldPosition - info.Position).Normal;
		Free( (away + Vector3.Up * 0.5f) * (blast ? 900 : 200), info.Position );
	}

	void Free( Vector3 velocity, Vector3 at )
	{
		Loose = true;
		var body = AddComponent<Rigidbody>();
		// A smashed fence panel is a light plank, whatever the game calls it for staying put.
		body.MassOverride = Fixed ? 80 : Math.Clamp( Mass, 5, 3000 );

		body.ApplyImpulseAt( at, velocity * body.Mass * 0.5f );
	}
}
