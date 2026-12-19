using System.Text;

namespace GtaSa.Formats;

/// <summary>
/// Reader for San Andreas "VER2" .img archives (models/gta3.img, models/gta_int.img, ...).
///
/// Layout:
///   char[4]  magic        "VER2"
///   uint32   entryCount
///   entry[entryCount] (32 bytes each):
///     uint32   offset        in 2048-byte sectors
///     uint16   streamingSize in sectors
///     uint16   archiveSize   in sectors (only used when streamingSize is 0)
///     char[24] name          null terminated
///
/// GTA III / Vice City use a separate .dir file instead and are not handled here.
/// </summary>
public sealed class ImgArchive
{
	public const int SectorSize = 2048;

	public readonly record struct Entry( string Name, long Offset, long Size );

	/// <summary>Archive name without extension, e.g. "gta3".</summary>
	public string Name { get; }
	public IReadOnlyList<Entry> Entries => _entries;

	readonly Func<Stream> _open;
	readonly List<Entry> _entries = new();
	readonly Dictionary<string, Entry> _byName = new( StringComparer.OrdinalIgnoreCase );

	ImgArchive( string name, Func<Stream> open )
	{
		Name = name;
		_open = open;
	}

	/// <summary>
	/// Reads the directory. <paramref name="open"/> must return a new seekable stream each call,
	/// because resource loaders may read from several threads at once.
	/// Returns null when the file is not a VER2 archive.
	/// </summary>
	public static ImgArchive TryOpen( string name, Func<Stream> open )
	{
		using var stream = open();
		using var br = new BinaryReader( stream );

		if ( stream.Length < 8 ) return null;
		var magic = br.ReadBytes( 4 );
		if ( !magic.AsSpan().SequenceEqual( "VER2"u8 ) ) return null;

		var count = br.ReadUInt32();
		if ( count > 200_000 || 8 + count * 32L > stream.Length )
			throw new InvalidDataException( $"{name}.img: bad entry count {count}" );

		var archive = new ImgArchive( name, open );
		var dir = br.ReadBytes( (int)count * 32 );

		for ( var i = 0; i < count; i++ )
		{
			var e = dir.AsSpan( i * 32, 32 );
			var offset = BitConverter.ToUInt32( e[..4] );
			var streaming = BitConverter.ToUInt16( e[4..6] );
			var archived = BitConverter.ToUInt16( e[6..8] );

			var nameBytes = e[8..32];
			var len = nameBytes.IndexOf( (byte)0 );
			if ( len < 0 ) len = nameBytes.Length;
			var entryName = Encoding.ASCII.GetString( nameBytes[..len] ).Trim();
			if ( entryName.Length == 0 ) continue;

			var sectors = streaming != 0 ? streaming : archived;
			var entry = new Entry( entryName, (long)offset * SectorSize, (long)sectors * SectorSize );

			archive._entries.Add( entry );
			archive._byName.TryAdd( entryName, entry ); // first one wins, like the game
		}

		return archive;
	}

	public bool TryGet( string fileName, out Entry entry ) => _byName.TryGetValue( fileName, out entry );

	public byte[] Read( Entry entry )
	{
		using var stream = _open();
		var available = Math.Max( 0, stream.Length - entry.Offset );
		var size = (int)Math.Min( entry.Size, available );

		var data = new byte[size];
		stream.Seek( entry.Offset, SeekOrigin.Begin );
		stream.ReadExactly( data, 0, size );
		return data;
	}
}
