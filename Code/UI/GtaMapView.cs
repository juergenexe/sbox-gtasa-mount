using Sandbox.UI;

namespace GtaSa;

/// <summary>
/// The whole of San Andreas on the pause menu: drag to move it, the mouse wheel zooms on the pointer, and a
/// right click puts a waypoint there (or takes it away). Shows you, other players, the radar's blips, gang
/// territories and the name of the area under the pointer.
/// </summary>
public sealed class GtaMapView : Panel
{
	const float World = 6000; // metres across the map

	readonly Panel _image, _turf, _blips, _player, _waypoint, _info;
	readonly Label _zone, _hint;

	/// <summary>Where the middle of the view is on the map (0 to 1 across and down), and how far it's zoomed in.</summary>
	static Vector2 _center = new( 0.5f, 0.5f );
	static float _zoom = 1.6f;
	static bool _wasOpen;
	bool _seaSet;

	/// <summary>Where the view is centred on the map, 0 to 1 across and down.</summary>
	public static Vector2 Center => _center;

	bool _dragging;
	Vector2 _dragFrom;
	TimeSince _sinceZone = 10;

	readonly List<Panel> _blipPool = new();
	readonly List<Panel> _turfPool = new();

	public GtaMapView()
	{
		AddClass( "map-view" );
		_image = Add.Panel( "map-image" );
		_turf = _image.Add.Panel( "turf-layer" );
		_blips = Add.Panel( "blip-layer" );
		_waypoint = _blips.Add.Panel( "waypoint" );
		_player = _blips.Add.Panel( "player" );
		_player.Style.BackgroundImage = HudKit.Arrow;
		_info = Add.Panel( "map-info" );
		_zone = _info.AddChild<Label>( "zone" );
		_hint = _info.AddChild<Label>( "hint" );
		_hint.Text = "Drag to move   ·   Wheel to zoom   ·   Right-click for a waypoint   ·   Space finds you";
	}

	static Vector2 ToMap( Vector3 world )
	{
		var gx = -world.y / GtaConvert.Scale;
		var gy = world.x / GtaConvert.Scale;
		return new Vector2( (gx + World / 2) / World, (World / 2 - gy) / World );
	}

	static Vector3 ToWorld( Vector2 map, float z )
	{
		var gx = map.x * World - World / 2;
		var gy = World / 2 - map.y * World;
		return new Vector3( gy, -gx, 0 ) * GtaConvert.Scale + Vector3.Up * z;
	}

	/// <summary>Size of the whole map on screen, in screen pixels.</summary>
	float MapPixels => MathF.Min( Box.Rect.Width, Box.Rect.Height ) * _zoom;

	Vector2 MapToLocal( Vector2 map ) => Box.Rect.Size / 2 + (map - _center) * MapPixels;
	Vector2 LocalToMap( Vector2 local ) => _center + (local - Box.Rect.Size / 2) / MapPixels;

	Component LocalPlayer() => Game.ActiveScene.GetAllComponents<PlayerController>().FirstOrDefault( p => !p.IsProxy );

	public override void Tick()
	{
		base.Tick();
		if ( Box.Rect.Width <= 0 ) return;
		var assets = GtaHudAssets.Get();
		var player = LocalPlayer();

		// Each time the menu opens, it opens on where you are.
		if ( GtaMenu.IsOpen && !_wasOpen && player.IsValid() ) _center = ToMap( player.WorldPosition );
		_wasOpen = GtaMenu.IsOpen;

		// Past the edges, the sea carries on in the map's own colour.
		if ( !_seaSet && assets?.RadarMap is { } pixels )
		{
			_seaSet = true;
			Style.BackgroundColor = new Color32( pixels[0], pixels[1], pixels[2] );
		}
		if ( Input.Keyboard.Pressed( "space" ) && player.IsValid() ) _center = ToMap( player.WorldPosition );

		_center = new Vector2( Math.Clamp( _center.x, 0, 1 ), Math.Clamp( _center.y, 0, 1 ) );

		var scale = ScaleFromScreen;
		var size = MapPixels;
		var origin = MapToLocal( Vector2.Zero );
		_image.Style.Left = Length.Pixels( origin.x * scale );
		_image.Style.Top = Length.Pixels( origin.y * scale );
		_image.Style.Width = Length.Pixels( size * scale );
		_image.Style.Height = Length.Pixels( size * scale );
		if ( assets?.MapTexture() is { } texture && _image.Style.BackgroundImage != texture ) _image.Style.BackgroundImage = texture;

		UpdateTurf();
		UpdateBlips( assets, player );

		// The name of the area under the pointer.
		if ( _sinceZone > 0.1f && Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) is GtaSaMount mount && Box.Rect.IsInside( Mouse.Position ) )
		{
			_sinceZone = 0;
			var map = LocalToMap( MousePosition );
			var gta = new Vector3( map.x * World - World / 2, World / 2 - map.y * World, 20 );
			_zone.Text = mount.ZoneName( gta ) ?? "";
		}
	}

	void Place( Panel panel, Vector2 map, float rotation = 0 )
	{
		var local = MapToLocal( map ) * ScaleFromScreen;
		panel.Style.Left = Length.Pixels( local.x );
		panel.Style.Top = Length.Pixels( local.y );
		var t = new PanelTransform();
		t.AddTranslate( Length.Percent( -50 ), Length.Percent( -50 ) );
		if ( rotation != 0 ) t.AddRotation( 0, 0, rotation );
		panel.Style.Transform = t;
	}

	void UpdateBlips( GtaHudAssets assets, Component player )
	{
		var used = 0;
		Panel Next()
		{
			if ( used == _blipPool.Count ) _blipPool.Add( _blips.Add.Panel( "blip" ) );
			var p = _blipPool[used++];
			p.Style.Display = DisplayMode.Flex;
			return p;
		}

		foreach ( var blip in GtaHud.Blips )
		{
			var p = Next();
			var texture = blip.Icon is null ? null : assets?.Blip( blip.Icon );
			p.SetClass( "icon", texture is not null );
			p.Style.BackgroundImage = texture;
			p.Style.BackgroundColor = texture is null ? blip.Color : Color.Transparent;
			Place( p, ToMap( blip.Position ) );
		}

		foreach ( var other in Game.ActiveScene.GetAllComponents<PlayerController>() )
		{
			if ( other == player ) continue;
			var p = Next();
			p.SetClass( "icon", false );
			p.Style.BackgroundImage = null;
			p.Style.BackgroundColor = new Color32( 255, 140, 200 );
			Place( p, ToMap( other.WorldPosition ) );
		}

		for ( var i = used; i < _blipPool.Count; i++ ) _blipPool[i].Style.Display = DisplayMode.None;

		_waypoint.Style.Display = GtaHud.Waypoint is null ? DisplayMode.None : DisplayMode.Flex;
		if ( GtaHud.Waypoint is { } w ) Place( _waypoint, ToMap( w ) );

		_player.Style.Display = player.IsValid() ? DisplayMode.Flex : DisplayMode.None;
		if ( player is PlayerController controller )
		{
			var face = controller.Renderer.IsValid() ? controller.Renderer.WorldRotation.Forward : controller.EyeAngles.WithPitch( 0 ).Forward;
			// Clockwise from north, as the map is drawn.
			var heading = MathF.Atan2( -face.y, face.x ).RadianToDegree();
			Place( _player, ToMap( controller.WorldPosition ), heading );
		}
	}

	void UpdateTurf()
	{
		var areas = GtaGangs.ShowTurf ? GtaHud.RadarAreas : [];
		for ( var i = 0; i < areas.Count; i++ )
		{
			if ( i == _turfPool.Count ) _turfPool.Add( _turf.Add.Panel( "turf" ) );
			var (min, max, color) = areas[i];
			var p = _turfPool[i];
			p.Style.Display = DisplayMode.Flex;
			p.Style.Left = Length.Percent( (min.x + World / 2) / World * 100 );
			p.Style.Top = Length.Percent( (World / 2 - max.y) / World * 100 );
			p.Style.Width = Length.Percent( (max.x - min.x) / World * 100 );
			p.Style.Height = Length.Percent( (max.y - min.y) / World * 100 );
			p.Style.BackgroundColor = color;
		}
		for ( var i = areas.Count; i < _turfPool.Count; i++ ) _turfPool[i].Style.Display = DisplayMode.None;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		base.OnMouseDown( e );
		if ( e.MouseButton != MouseButtons.Left ) return;
		_dragging = true;
		_dragFrom = MousePosition;
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		base.OnMouseUp( e );
		_dragging = false;
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		base.OnMouseMove( e );
		if ( !_dragging ) return;
		var now = MousePosition;
		_center -= (now - _dragFrom) / MapPixels;
		_dragFrom = now;
	}

	public override void OnMouseWheel( Vector2 value )
	{
		// Zoom on the point under the pointer, so it stays put.
		var before = LocalToMap( MousePosition );
		_zoom = Math.Clamp( _zoom * MathF.Pow( 1.18f, -value.y ), 0.9f, 14 );
		var after = LocalToMap( MousePosition );
		_center += before - after;
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		base.OnRightClick( e );
		var map = LocalToMap( MousePosition );
		if ( GtaHud.Waypoint is { } w && (MapToLocal( ToMap( w ) ) - MousePosition).Length < 16 )
		{
			GtaHud.Waypoint = null;
			return;
		}
		GtaHud.Waypoint = ToWorld( map, LocalPlayer()?.WorldPosition.z ?? 0 );
	}
}
