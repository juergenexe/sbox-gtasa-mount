namespace GtaSa;

/// <summary>
/// San Andreas' HUD on its own maps: the round radar bottom left (the game's own map tiles, turning with the
/// camera), and top right the weapon icon and ammo, the clock, armour and health bars, money and wanted stars,
/// all in the game's fonts and colours. Sandbox's own health display steps aside while it's up.
///
/// Console: gtasa_hud 0 brings back Sandbox's HUD.
/// </summary>
[Title( "GTA HUD" ), Category( "GTA San Andreas" ), Icon( "dashboard" )]
public sealed partial class GtaHud : Component
{
	[ConVar( "gtasa_hud", Help = "Show San Andreas' HUD on its maps (0 shows Sandbox's own)" )]
	public static bool ShowHud { get; set; } = true;

	[ConVar( "gtasa_hud_style", Saved = true, Help = "hd (default): the HUD redrawn sharp at screen resolution. classic: the game's own fonts and pixel art." )]
	public static string Style { get; set; } = "hd";

	public static bool Classic => string.Equals( Style, "classic", StringComparison.OrdinalIgnoreCase );

	/// <summary>Where the player put a marker on the map, in world space, or null.</summary>
	public static Vector3? Waypoint { get; set; }

	/// <summary>The local player's money, as GTA counts it.</summary>
	public static int Money { get; set; }
	/// <summary>The local player's wanted level, 0 to 6.</summary>
	public static int WantedLevel { get; set; }

	/// <summary>Stars flash while the police have lost sight of the player, like the game's.</summary>
	public static bool WantedFlashing { get; set; }

	static string _message;
	static TimeSince _sinceMessage = 100;

	/// <summary>A big message in the middle of the screen for a few seconds ("wasted", "busted").</summary>
	public static void ShowMessage( string text )
	{
		_message = text;
		_sinceMessage = 0;
	}
	/// <summary>Radar overlays drawn into the map, such as gang territories: GTA area and colour.</summary>
	public static List<(Vector2 Min, Vector2 Max, Color Color)> RadarAreas { get; } = new();
	/// <summary>Radar blips for things other code wants shown: position and hud.txd icon name (or null for a dot).</summary>
	public static List<(Vector3 Position, string Icon, Color Color)> Blips { get; } = new();

	// The game's HUD colours.
	static readonly Color HealthColor = new Color32( 180, 25, 29 );
	static readonly Color ArmourColor = new Color32( 225, 225, 225 );
	static readonly Color MoneyColor = new Color32( 54, 104, 44 );
	static readonly Color ClockColor = new Color32( 225, 225, 225 );
	static readonly Color StarColor = new Color32( 144, 98, 16 );
	static readonly Color AmmoColor = new Color32( 172, 203, 241 );

	Component _player;
	TypeDescription _playerType;
	Component _inventory;
	TypeDescription _inventoryType;
	TimeSince _sincePlayerLookup = 10;
	GameObject _hiddenVitals;

	Texture _radar;
	byte[] _radarPixels;
	TimeSince _sinceRadar;
	int RadarPixels => Classic ? 192 : 320;

	float _shownMoney;

	string _zone;
	TimeSince _sinceZone = 100;
	TimeSince _sinceZoneCheck = 10;
	string _vehicle;
	TimeSince _sinceVehicle = 100;
	GameObject _lastDriving;
	const float NameTime = 4;

	static readonly Color ZoneColor = new Color32( 205, 215, 230 );
	static readonly Color VehicleColor = new Color32( 120, 190, 100 );

	protected override void OnDisabled()
	{
		RestoreSandboxHud();
		_radar?.Dispose();
		_radar = null;
	}

	protected override void OnUpdate()
	{
		if ( !ShowHud )
		{
			RestoreSandboxHud();
			return;
		}

		var camera = Scene.Camera;
		if ( camera is null ) return;
		var assets = GtaHudAssets.Get();
		if ( assets?.Pricedown is null ) return;

		// "Wasted" and "busted" show the moment they happen, even while the rest of the HUD is down for the
		// death camera.
		FindPlayer();
		if ( _player is null || Get<bool>( _player, _playerType, "WantsHideHud" ) )
		{
			if ( Classic ) DrawMessage( camera.Hud, assets, Screen.Size, Screen.Size.y / 448f );
			else DrawMessageHd( camera.Hud, Screen.Size );
			return;
		}
		HideSandboxHud();

		var hud = camera.Hud;
		var screen = Screen.Size;
		var s = screen.y / 448f;

		if ( GtaMenu.IsOpen ) return;

		if ( Classic )
		{
			DrawPlayerInfo( hud, assets, screen, s );
			DrawRadar( hud, assets, camera, s, screen );
			DrawNames( hud, assets, screen, s );
			DrawMessage( hud, assets, screen, s );
		}
		else
		{
			DrawPlayerInfoHd( hud, assets, screen );
			DrawRadarHd( hud, assets, camera, screen );
			DrawNamesHd( screen );
			DrawMessageHd( hud, screen );
		}
		DrawCrosshair( hud, assets, screen, s );
	}

	/// <summary>The game's crosshair while you aim a gun in third person (sandbox's drops out over the shoulder).</summary>
	void DrawCrosshair( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 screen, float s )
	{
		if ( a.Crosshair is null ) return;
		var body = Scene.GetAllComponents<GtaPlayerBody>().FirstOrDefault( b => b.AimingGun );
		if ( body is null || !body.Controller.ThirdPerson ) return;
		var size = 26 * s;
		hud.DrawTexture( a.Crosshair, new Rect( screen / 2 - size / 2, new Vector2( size ) ) );
	}

	void DrawMessage( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 screen, float s )
	{
		if ( _message is null || _sinceMessage > 4 ) return;
		var alpha = Math.Clamp( (4 - _sinceMessage) / 0.6f, 0, 1 ) * Math.Clamp( _sinceMessage / 0.3f, 0, 1 );
		var h = 46 * s;
		var w = a.Pricedown.Measure( _message, h, 1 );
		a.Pricedown.Draw( hud, _message, new Vector2( (screen.x - w) / 2, screen.y * 0.42f ), h, ((Color)new Color32( 190, 30, 30 )).WithAlpha( alpha ), 1, 2.2f * s );
	}

	// ----- player ------------------------------------------------------------------------------------------

	void FindPlayer()
	{
		if ( _player.IsValid() && _sincePlayerLookup < 2 ) return;
		_sincePlayerLookup = 0;
		_player = null;
		_inventory = null;

		// Only the players' own objects: walking every component in a map this size each time is far too slow.
		foreach ( var c in Scene.GetAllComponents<PlayerController>().SelectMany( p => p.GameObject.Components.GetAll() ) )
		{
			if ( c.GetType().Name != "Player" || c.IsProxy ) continue;
			var type = TypeLibrary.GetType( c.GetType() );
			if ( type?.GetProperty( "IsLocalPlayer" ) is { } local && local.GetValue( c ) is false ) continue;
			_player = c;
			_playerType = type;
			break;
		}

		if ( _player is null ) return;
		_inventory = _player.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "PlayerInventory" );
		_inventoryType = _inventory is null ? null : TypeLibrary.GetType( _inventory.GetType() );
	}

	static T Get<T>( object target, TypeDescription type, string name )
	{
		if ( target is null || type?.GetProperty( name ) is not { } p ) return default;
		return p.GetValue( target ) is T v ? v : default;
	}

	/// <summary>
	/// Sandbox's own health and ammo box would sit on top of the radar. It paints into the HUD layer's canvas,
	/// which keeps drawing its last picture once it stops updating, so the canvas is rebuilt without it.
	/// </summary>
	void HideSandboxHud()
	{
		if ( _hiddenVitals.IsValid() ) return;
		var vitals = Scene.Directory.FindByName( "Vitals" ).FirstOrDefault( v => v.Parent?.Name == "Hud" );
		if ( vitals is null || !vitals.Enabled ) return;
		vitals.Enabled = false;
		_hiddenVitals = vitals;
		RebuildSandboxCanvas( vitals.Parent );
	}

	void RestoreSandboxHud()
	{
		if ( _hiddenVitals.IsValid() ) _hiddenVitals.Enabled = true;
		_hiddenVitals = null;
	}

	static void RebuildSandboxCanvas( GameObject hud )
	{
		var layer = hud?.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "HudLayer" );
		if ( layer is null || !layer.Enabled ) return;
		layer.Enabled = false;
		layer.Enabled = true;
	}

	// ----- top right: weapon, clock, bars, money, stars -------------------------------------------------------

	void DrawPlayerInfo( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 screen, float s )
	{
		var right = screen.x - 30 * s;
		var top = 16 * s;

		// Clock, top right.
		var hour = GtaTimeCycle.Current?.Hour ?? 12;
		var clock = $"{(int)hour:00}:{(int)(hour % 1 * 60):00}";
		var textH = 21 * s;
		var stretch = 1.15f;
		a.Pricedown.Draw( hud, clock, new Vector2( right - a.Pricedown.Measure( clock, textH, stretch ), top ), textH, ClockColor, stretch, 1.4f * s );

		// Armour then health, under the clock.
		var barW = 84 * s;
		var barH = 8.5f * s;
		var barX = right - barW;
		var y = top + textH + 6 * s;
		var health = Get<float>( _player, _playerType, "Health" );
		var maxHealth = MathF.Max( 1, Get<float>( _player, _playerType, "MaxHealth" ) );
		var armour = Get<float>( _player, _playerType, "Armour" );
		var maxArmour = MathF.Max( 1, Get<float>( _player, _playerType, "MaxArmour" ) );

		if ( armour > 0 )
		{
			Bar( hud, new Rect( barX, y, barW, barH ), armour / maxArmour, ArmourColor, s );
			y += barH + 5 * s;
		}

		// GTA flashes the health bar when it's low.
		if ( health / maxHealth > 0.25f || Time.Now % 0.8f < 0.5f )
			Bar( hud, new Rect( barX, y, barW, barH ), health / maxHealth, HealthColor, s );
		y += barH + 6 * s;

		// Weapon icon left of the clock and bars, with its ammo under it.
		var iconSize = 50 * s;
		var iconRect = new Rect( barX - iconSize - 8 * s, top, iconSize, iconSize );
		var weapon = Get<BaseCombatWeapon>( _inventory, _inventoryType, "ActiveWeapon" );
		var icon = WeaponIcon( a, weapon );
		hud.DrawCircle( iconRect.Center, new Vector2( iconSize, iconSize ), Color.Black.WithAlpha( 0.35f ) );
		if ( icon is not null ) hud.DrawTexture( icon, iconRect );

		if ( weapon.IsValid() && weapon.UsesAmmo )
		{
			// Sandbox gives unlimited reserve ammo by default: then only the clip is worth showing.
			var unlimited = weapon.Ammo1 > 99999;
			var ammo = unlimited ? $"{weapon.Clip1}"
				: weapon.UsesClips ? $"{weapon.Ammo1 + weapon.Clip1}-{weapon.Clip1}"
				: $"{weapon.Ammo1 + weapon.Clip1}";
			var ammoH = 13 * s;
			var w = a.Subtitles.Measure( ammo, ammoH );
			a.Subtitles.Draw( hud, ammo, new Vector2( iconRect.Center.x - w / 2, iconRect.Bottom - ammoH * 0.6f ), ammoH, AmmoColor, 1, 1 * s );
		}

		// Money, counting up to the real amount like the game.
		_shownMoney = Money > _shownMoney ? MathF.Min( Money, _shownMoney + MathF.Max( 1, (Money - _shownMoney) * 6 * Time.Delta ) ) : Money;
		var money = Money < 0 ? $"-${-(int)_shownMoney:0000000}" : $"${(int)_shownMoney:00000000}";
		y = MathF.Max( y, iconRect.Bottom + 4 * s );
		a.Pricedown.Draw( hud, money, new Vector2( right - a.Pricedown.Measure( money, textH, stretch ), y ), textH, MoneyColor, stretch, 1.4f * s );
		y += textH + 4 * s;

		// Wanted stars: gold for each level, faint for the rest once wanted.
		if ( WantedLevel > 0 )
		{
			var starH = 19 * s;
			var starW = a.Gothic.Measure( "]", starH );
			for ( var i = 0; i < 6; i++ )
			{
				var lit = 5 - i < WantedLevel && !(WantedFlashing && Time.Now % 0.5f < 0.25f);
				var x = right - (i + 1) * starW;
				var color = lit ? StarColor : Color.Black.WithAlpha( 0.45f );
				a.Gothic.Draw( hud, "]", new Vector2( x, y ), starH, color, 1, lit ? 1.2f * s : 0 );
			}
		}
	}

	static void Bar( Sandbox.Rendering.HudPainter hud, Rect rect, float fraction, Color color, float s )
	{
		var border = MathF.Max( 1, 1.6f * s );
		hud.DrawRect( rect.Grow( border ), Color.Black );
		hud.DrawRect( rect, color.Darken( 0.55f ) );
		var fill = rect;
		fill.Width = rect.Width * Math.Clamp( fraction, 0, 1 );
		if ( fill.Width > 0 ) hud.DrawRect( fill, color );
	}

	Texture WeaponIcon( GtaHudAssets a, BaseCombatWeapon weapon )
	{
		if ( !weapon.IsValid() ) return a.Fist;
		if ( weapon is GtaWeapon gta ) return a.WeaponIcon( gta.GtaName ) ?? a.Fist;
		return weapon.DisplayIcon ?? a.Fist;
	}

	// ----- bottom right: area and vehicle names ----------------------------------------------------------------

	/// <summary>Like the game: the area's name when you walk or drive into it, and the car's name when you get in.</summary>
	/// <summary>Notice when the area or the vehicle you're in changes, so its name can show.</summary>
	void UpdateNames()
	{
		if ( _sinceZoneCheck > 0.5f && Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) is GtaSaMount mount )
		{
			_sinceZoneCheck = 0;
			var p = _player.WorldPosition;
			var zone = mount.ZoneName( new Vector3( -p.y, p.x, p.z ) / GtaConvert.Scale );
			if ( zone is not null && zone != _zone )
			{
				// The first one after loading shows too, so you know where you are.
				_zone = zone;
				_sinceZone = 0;
			}
		}

		var driving = Get<GameObject>( _player, _playerType, "Driving" );
		if ( driving != _lastDriving )
		{
			_lastDriving = driving;
			_vehicle = driving.IsValid() ? driving.Root.Name : null;
			_sinceVehicle = 0;
		}
	}

	void DrawNames( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 screen, float s )
	{
		UpdateNames();
		var right = screen.x - 30 * s;
		var bottom = screen.y - 24 * s;

		if ( _vehicle is not null && _sinceVehicle < NameTime )
		{
			var h = 17 * s;
			var text = _vehicle.ToUpperInvariant();
			var w = a.Menu.Measure( text, h, 1.1f );
			a.Menu.Draw( hud, text, new Vector2( right - w, bottom - h ), h, VehicleColor.WithAlpha( Fade( _sinceVehicle ) ), 1.1f, 1.3f * s );
			bottom -= h + 6 * s;
		}

		if ( _zone is not null && _sinceZone < NameTime )
		{
			var h = 30 * s;
			var w = a.Gothic.Measure( _zone, h );
			a.Gothic.Draw( hud, _zone, new Vector2( right - w, bottom - h ), h, ZoneColor.WithAlpha( Fade( _sinceZone ) ), 1, 1.6f * s );
		}
	}

	static float Fade( float since ) => MathX.Clamp( Math.Min( since / 0.3f, (NameTime - since) / 0.6f ), 0, 1 );

	// ----- radar ---------------------------------------------------------------------------------------------

	void DrawRadar( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, CameraComponent camera, float s, Vector2 screen )
	{
		var radius = 47 * s;
		var center = new Vector2( 40 * s + radius, screen.y - 22 * s - radius );

		var playerPos = _player.WorldPosition;
		var forward = camera.WorldRotation.Forward;
		var heading = MathF.Atan2( -forward.y, forward.x ); // GTA: clockwise from north, in radians
		var driving = Get<bool>( _player, _playerType, "IsDriving" );
		var speed = driving ? (_player.GameObject.Components.Get<Rigidbody>( FindMode.InAncestors )?.Velocity.Length ?? 0) : 0;
		var range = driving ? MathX.Lerp( 220, 350, MathX.Clamp( speed / GtaConvert.Scale / 40f, 0, 1 ) ) : 180f;

		if ( _radar is null || _sinceRadar > 1 / 30f )
		{
			_sinceRadar = 0;
			RenderRadar( a, playerPos, heading, range );
		}

		hud.DrawCircle( center, new Vector2( radius * 2 + 7 * s, radius * 2 + 7 * s ), Color.Black );
		if ( _radar is not null ) hud.DrawTexture( _radar, new Rect( center - radius, new Vector2( radius * 2 ) ) );

		// Blips from other code, then other players.
		foreach ( var blip in Blips ) DrawBlip( hud, a, center, radius, playerPos, heading, range, blip.Position, blip.Icon, blip.Color, s );
		foreach ( var otherController in Scene.GetAllComponents<PlayerController>() )
		{
			var other = otherController.GameObject;
			if ( other == _player.GameObject ) continue;
			DrawBlip( hud, a, center, radius, playerPos, heading, range, other.WorldPosition, null, new Color32( 255, 140, 200 ), s );
		}

		// The player's arrow turns with where they face, relative to the camera.
		// The controller turns the body and the view, not the player object itself.
		var controller = _player.GetComponent<PlayerController>();
		var face = controller?.Renderer.IsValid() == true ? controller.Renderer.WorldRotation.Forward
			: controller.IsValid() ? controller.EyeAngles.WithPitch( 0 ).Forward : _player.WorldRotation.Forward;
		var playerHeading = MathF.Atan2( -face.y, face.x );
		if ( a.RadarCentre is not null )
		{
			var size = 13 * s;
			hud.SetMatrix( Matrix.CreateRotationZ( (playerHeading - heading).RadianToDegree(), new Vector3( center.x, center.y, 0 ) ) );
			hud.DrawTexture( a.RadarCentre, new Rect( center - size / 2, new Vector2( size ) ) );
			hud.SetMatrix( Matrix.Identity );
		}

		// North, on the rim.
		if ( a.RadarNorth is not null )
		{
			var n = center + new Vector2( -MathF.Sin( heading ), -MathF.Cos( heading ) ) * radius;
			var size = 12 * s;
			hud.DrawTexture( a.RadarNorth, new Rect( n - size / 2, new Vector2( size ) ) );
		}
	}

	void DrawBlip( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 center, float radius, Vector3 from, float heading, float range, Vector3 to, string icon, Color color, float s )
	{
		var d = to - from;
		var east = -d.y / GtaConvert.Scale;
		var north = d.x / GtaConvert.Scale;
		var u = (east * MathF.Cos( heading ) - north * MathF.Sin( heading )) / range;
		var v = -(east * MathF.Sin( heading ) + north * MathF.Cos( heading )) / range;
		var offset = new Vector2( u, v );
		if ( icon is not null && offset.Length > 1 ) return; // places only show nearby
		if ( offset.Length > 1 ) offset = offset.Normal; // GTA pins far blips to the rim
		var p = center + offset * radius;

		var texture = icon is null ? null : a.Blip( icon );
		if ( texture is not null )
		{
			var size = 14 * s;
			hud.DrawTexture( texture, new Rect( p - size / 2, new Vector2( size ) ) );
			return;
		}

		var dot = 5 * s;
		hud.DrawRect( new Rect( p - (dot + 2 * s) / 2, new Vector2( dot + 2 * s ) ), Color.Black );
		hud.DrawRect( new Rect( p - dot / 2, new Vector2( dot ) ), color );
	}

	/// <summary>
	/// Draw the circle of map around the player into a small texture, turned so the camera looks up the radar.
	/// The map is one 1536-pixel image for the 6000 x 6000 metres of San Andreas.
	/// </summary>
	void RenderRadar( GtaHudAssets a, Vector3 position, float heading, float range )
	{
		var n = RadarPixels;
		if ( _radar is not null && _radar.Width != n ) { _radar.Dispose(); _radar = null; _radarPixels = null; }
		_radarPixels ??= new byte[n * n * 4];
		_radar ??= Texture.Create( n, n ).WithDynamicUsage().Finish();

		// The HD HUD reads the map from a smoothly enlarged copy once it's ready.
		var sharp = !Classic ? a.SharpMap() : null;
		var map = sharp ?? a.RadarMap;
		var size = sharp is not null ? GtaHudAssets.SharpSize : GtaHudAssets.RadarSize;
		var metresPerPixel = 6000f / size;

		var gx = -position.y / GtaConvert.Scale;
		var gy = position.x / GtaConvert.Scale;
		var cx = (gx + 3000) / metresPerPixel;
		var cy = (3000 - gy) / metresPerPixel;
		var radiusPx = range / metresPerPixel;
		var sin = MathF.Sin( heading );
		var cos = MathF.Cos( heading );

		// Only the turf the radar can reach this time.
		var reach = range * 1.5f; // range is in GTA units (metres), like the turf
		var areas = RadarAreas.Where( a => a.Max.x > gx - reach && a.Min.x < gx + reach && a.Max.y > gy - reach && a.Min.y < gy + reach ).ToArray();

		for ( var py = 0; py < n; py++ )
		{
			var v = (py + 0.5f) / n * 2 - 1;
			for ( var px = 0; px < n; px++ )
			{
				var u = (px + 0.5f) / n * 2 - 1;
				var o = (py * n + px) * 4;
				var dist = MathF.Sqrt( u * u + v * v );
				if ( dist > 1 )
				{
					_radarPixels[o + 3] = 0;
					continue;
				}

				// Screen right is the camera's right, screen up is its forward.
				var east = u * cos + -v * sin;
				var north = -u * sin + -v * cos;
				var mx = cx + east * radiusPx;
				var my = cy - north * radiusPx;
				Sample( map, size, mx, my, _radarPixels, o );

				var mgx = mx * metresPerPixel - 3000;
				var mgy = 3000 - my * metresPerPixel;
				foreach ( var area in areas )
				{
					if ( mgx < area.Min.x || mgx > area.Max.x || mgy < area.Min.y || mgy > area.Max.y ) continue;
					var t = area.Color.a;
					_radarPixels[o] = (byte)(_radarPixels[o] * (1 - t) + area.Color.r * 255 * t);
					_radarPixels[o + 1] = (byte)(_radarPixels[o + 1] * (1 - t) + area.Color.g * 255 * t);
					_radarPixels[o + 2] = (byte)(_radarPixels[o + 2] * (1 - t) + area.Color.b * 255 * t);
				}

				// Soft edge.
				_radarPixels[o + 3] = (byte)(255 * MathX.Clamp( (1 - dist) * n * 0.5f, 0, 1 ));
			}
		}

		_radar.Update( _radarPixels, 0, 0, n, n );
	}

	static void Sample( byte[] map, int size, float x, float y, byte[] dst, int o )
	{
		x = Math.Clamp( x - 0.5f, 0, size - 1.001f );
		y = Math.Clamp( y - 0.5f, 0, size - 1.001f );
		var x0 = (int)x;
		var y0 = (int)y;
		var fx = x - x0;
		var fy = y - y0;
		var i00 = (y0 * size + x0) * 4;
		var i10 = i00 + 4;
		var i01 = i00 + size * 4;
		var i11 = i01 + 4;
		for ( var c = 0; c < 3; c++ )
		{
			var top = map[i00 + c] + (map[i10 + c] - map[i00 + c]) * fx;
			var bottom = map[i01 + c] + (map[i11 + c] - map[i01 + c]) * fx;
			dst[o + c] = (byte)(top + (bottom - top) * fy);
		}
	}
}
