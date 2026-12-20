namespace GtaSa.Formats;

/// <summary>
/// San Andreas' road and footpath network: data/Paths/NODES0-63.DAT, one file per 750-unit square of the map
/// (8 by 8, from -3000). Each file lists its road nodes, then its footpath nodes, then for each node its links to
/// neighbours (which may be in another square). Every road link also points at a "navi" node in the middle of the
/// road, which says which way the road runs and how many lanes there are each way.
/// </summary>
public sealed class PathNetwork
{
	public sealed class Node
	{
		/// <summary>GTA units (metres), z up.</summary>
		public Vector3 Position;
		public bool Road;
		public float Width;
		public uint Flags;
		public List<Link> Links = new();

		/// <summary>0 (busy) to 3 (empty): how much traffic or how many people the game puts here.</summary>
		public int Density => (int)(Flags >> 4) & 3;
		public bool Boats => (Flags & (1 << 9)) != 0;
		public bool EmergencyOnly => (Flags & (1 << 10)) != 0;
		public bool Highway => (Flags & (1 << 13)) != 0;
		public bool Parking => (Flags & (1 << 21)) != 0;
	}

	/// <summary>A way from one node to the next, with how many lanes run that way (0: it's one-way against you).</summary>
	public sealed record Link( Node To, int Lanes, int LanesBack, float MedianWidth );

	public List<Node> Roads { get; } = new();
	public List<Node> Footpaths { get; } = new();

	const int HeaderSize = 20, NodeSize = 28, NaviSize = 14, LinkSize = 4, Filler = 768;

	public static PathNetwork Read( Func<int, byte[]> area )
	{
		var result = new PathNetwork();
		var files = new (byte[] Data, int Nodes, int Navis, int Links, Node[] Parsed)[64];
		var byId = new Dictionary<(int Area, int Id), Node>();
		var navis = new Dictionary<(int Area, int Id), (Vector2 Dir, int Width, int Left, int Right)>();

		for ( var a = 0; a < 64; a++ )
		{
			var data = area( a );
			if ( data is null || data.Length < HeaderSize ) continue;

			var count = BitConverter.ToInt32( data, 0 );
			var roads = BitConverter.ToInt32( data, 4 );
			var naviCount = BitConverter.ToInt32( data, 12 );
			var linkCount = BitConverter.ToInt32( data, 16 );
			if ( HeaderSize + count * NodeSize + naviCount * NaviSize + linkCount * (LinkSize + 2 + 1) + Filler > data.Length ) continue;

			var parsed = new Node[count];
			for ( var i = 0; i < count; i++ )
			{
				var o = HeaderSize + i * NodeSize;
				var node = new Node
				{
					Position = new Vector3( BitConverter.ToInt16( data, o + 8 ), BitConverter.ToInt16( data, o + 10 ), BitConverter.ToInt16( data, o + 12 ) ) / 8f,
					Width = data[o + 22] / 8f,
					Flags = BitConverter.ToUInt32( data, o + 24 ),
					Road = i < roads,
				};
				parsed[i] = node;
				byId[(BitConverter.ToUInt16( data, o + 18 ), BitConverter.ToUInt16( data, o + 20 ))] = node;
				(node.Road ? result.Roads : result.Footpaths).Add( node );
			}

			var naviStart = HeaderSize + count * NodeSize;
			for ( var i = 0; i < naviCount; i++ )
			{
				var o = naviStart + i * NaviSize;
				var flags = BitConverter.ToUInt32( data, o + 10 );
				navis[(a, i)] = (new Vector2( (sbyte)data[o + 8], (sbyte)data[o + 9] ) / 100f, (int)(flags & 0xFF), (int)(flags >> 8) & 7, (int)(flags >> 11) & 7);
			}

			files[a] = (data, count, naviCount, linkCount, parsed);
		}

		// Links reach across squares, so they're resolved once every square is read.
		for ( var a = 0; a < 64; a++ )
		{
			var (data, count, naviCount, linkCount, parsed) = files[a];
			if ( data is null ) continue;

			var linkStart = HeaderSize + count * NodeSize + naviCount * NaviSize;
			var naviLinkStart = linkStart + linkCount * LinkSize + Filler;

			for ( var i = 0; i < count; i++ )
			{
				var o = HeaderSize + i * NodeSize;
				var first = BitConverter.ToUInt16( data, o + 16 );
				var n = (int)(parsed[i].Flags & 0xF);
				for ( var k = 0; k < n; k++ )
				{
					var l = first + k;
					if ( l >= linkCount ) break;
					var target = (BitConverter.ToUInt16( data, linkStart + l * LinkSize ), BitConverter.ToUInt16( data, linkStart + l * LinkSize + 2 ));
					if ( !byId.TryGetValue( target, out var to ) || to.Road != parsed[i].Road ) continue;

					int lanes = 1, back = 1;
					float median = 0;
					if ( parsed[i].Road )
					{
						var naviLink = BitConverter.ToUInt16( data, naviLinkStart + l * 2 );
						if ( navis.TryGetValue( (naviLink >> 10, naviLink & 0x3FF), out var navi ) )
						{
							var along = new Vector2( to.Position.x - parsed[i].Position.x, to.Position.y - parsed[i].Position.y );
							var forward = Vector2.Dot( navi.Dir, along ) >= 0;
							(lanes, back) = forward ? (navi.Right, navi.Left) : (navi.Left, navi.Right);
							median = navi.Width / 8f;
						}
					}

					parsed[i].Links.Add( new Link( to, lanes, back, median ) );
				}
			}
		}

		return result;
	}
}

/// <summary>Finds path nodes near a point quickly.</summary>
public sealed class NodeGrid
{
	const float Cell = 50;
	readonly Dictionary<(int, int), List<PathNetwork.Node>> cells = new();

	public NodeGrid( IEnumerable<PathNetwork.Node> nodes )
	{
		foreach ( var n in nodes )
		{
			var key = Key( n.Position );
			if ( !cells.TryGetValue( key, out var list ) ) cells[key] = list = new();
			list.Add( n );
		}
	}

	static (int, int) Key( Vector3 p ) => ((int)MathF.Floor( p.x / Cell ), (int)MathF.Floor( p.y / Cell ));

	/// <summary>Nodes between <paramref name="min"/> and <paramref name="max"/> metres from a point (GTA units).</summary>
	public IEnumerable<PathNetwork.Node> Around( Vector3 p, float min, float max )
	{
		var (cx, cy) = Key( p );
		var r = (int)MathF.Ceiling( max / Cell );
		for ( var x = cx - r; x <= cx + r; x++ )
		for ( var y = cy - r; y <= cy + r; y++ )
		{
			if ( !cells.TryGetValue( (x, y), out var list ) ) continue;
			foreach ( var n in list )
			{
				var d = n.Position.WithZ( 0 ).Distance( p.WithZ( 0 ) );
				if ( d >= min && d <= max ) yield return n;
			}
		}
	}
}
