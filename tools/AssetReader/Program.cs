using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

bool items = args is ["--items", _, _];
if (!items && args.Length != 2)
{
    Console.Error.WriteLine("Usage: AssetReader [--items] <pak01_dir.vpk> <output-directory>");
    return 2;
}

var index = Path.GetFullPath(args[^2]);
var output = Path.GetFullPath(args[^1]);
if (!index.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Expected a VPK directory file.");
var itemsByAsset = items ? File.ReadLines(Path.Combine(AppContext.BaseDirectory, "items.tsv"))
    .Skip(1).Select(line => line.Split('\t')).ToDictionary(row => row[0], row => row[1]) : null;
var sources = ReadDirectory(index, itemsByAsset).ToArray();
if (itemsByAsset != null)
{
    if (itemsByAsset.Count == 0 || itemsByAsset.Values.Distinct().Count() != itemsByAsset.Count)
        throw new InvalidDataException("Empty or duplicate item names.");
    var byAsset = sources.ToDictionary(entry => entry.Name);
    Directory.CreateDirectory(output);
    var manifest = new List<string> { "asset\tname_zh\twidth\theight\tcrc32" };
    foreach (var (asset, name) in itemsByAsset)
    {
        if (!byAsset.TryGetValue(asset, out var entry) || !Regex.IsMatch(name, @"^[\p{L}\p{N}]+$"))
            throw new InvalidDataException($"Missing shop icon or invalid name: {asset}");
        var bitmap = Export(entry, name + ".png");
        manifest.Add($"{asset}\t{name}\t{bitmap.PixelWidth}\t{bitmap.PixelHeight}\t{entry.Crc:X8}");
    }
    File.WriteAllLines(Path.Combine(output, "items.tsv"), manifest);
    Console.WriteLine($"Exported {itemsByAsset.Count} shop icons to {output}");
    return 0;
}
if (sources.Length == 0)
    throw new InvalidDataException("No supported hero entries in the directory.");

// This is a curated join. The archive also contains unreleased heroes and form variants.
var roster = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "heroes.tsv"));
var variants = sources.ToDictionary(x => (x.Name, x.Variant));
foreach (var row in roster.Skip(1))
{
    string asset = row.Split('\t')[1];
    if (!variants.ContainsKey((asset, "mm")) || !variants.ContainsKey((asset, "card")))
        throw new InvalidDataException($"Missing minimap or card for roster asset: {asset}");
}

Directory.CreateDirectory(output);
var rows = new List<string> { "asset\tvariant\tfile\twidth\theight\tcrc32" };
foreach (var item in sources)
{
    var filename = $"{item.Name}_{item.Variant}.png";
    var bitmap = Export(item, filename);
    rows.Add($"{item.Name}\t{item.Variant}\t{filename}\t{bitmap.PixelWidth}\t{bitmap.PixelHeight}\t{item.Crc:X8}");
}
File.WriteAllLines(Path.Combine(output, "templates.tsv"), rows);
File.WriteAllLines(Path.Combine(output, "heroes.tsv"), roster);
Console.WriteLine($"Exported {sources.Length} textures to {output}");
return 0;

BitmapSource Export(Entry item, string filename)
{
    using var file = File.OpenRead($"{index[..^7]}{item.Archive:D3}.vpk");
    file.Position = item.Offset;
    var resource = new byte[item.Size];
    file.ReadExactly(resource);
    var bitmap = Decode(resource, item.Name);
    var png = new PngBitmapEncoder();
    png.Frames.Add(BitmapFrame.Create(bitmap));
    using var target = File.Create(Path.Combine(output, filename));
    png.Save(target);
    return bitmap;
}

static IEnumerable<Entry> ReadDirectory(string path, Dictionary<string,string>? itemNames)
{
    using var file = File.OpenRead(path);
    using var reader = new BinaryReader(file);
    if (reader.ReadUInt32() != 0x55AA1234 || reader.ReadUInt32() != 2)
        throw new InvalidDataException("Expected VPK version 2.");
    var limit = 28L + reader.ReadUInt32();
    if (limit > file.Length) throw new InvalidDataException("Truncated directory.");
    file.Position = 28;
    var names = new Regex(@"^([a-z0-9_]+)_(mm|card|card_critical|card_gloat)_(psd|png)$");

    string ReadName()
    {
        var sb = new StringBuilder();
        while (file.Position < limit)
        {
            byte c = reader.ReadByte();
            if (c == 0) return sb.ToString();
            sb.Append((char)c);
        }
        throw new InvalidDataException("Unterminated VPK name.");
    }

    while (ReadName() is { Length: > 0 } extension)
    while (ReadName() is { Length: > 0 } folder)
    while (ReadName() is { Length: > 0 } stem)
    {
        var crc = reader.ReadUInt32();
        var preload = reader.ReadUInt16();
        var part = reader.ReadUInt16();
        var offset = reader.ReadUInt32();
        var size = reader.ReadUInt32();
        if (reader.ReadUInt16() != ushort.MaxValue)
            throw new InvalidDataException("Invalid VPK directory entry.");
        file.Position += preload;
        if (extension != "vtex_c") continue;
        string name, variant;
        if (itemNames != null)
        {
            const string prefix = "panorama/images/items/";
            if (!folder.StartsWith(prefix, StringComparison.Ordinal) || !stem.EndsWith("_psd", StringComparison.Ordinal)) continue;
            name = folder[prefix.Length..] + "/" + stem[..^4];
            if (!itemNames.ContainsKey(name)) continue;
            variant = "item";
        }
        else
        {
            if (folder != "panorama/images/heroes") continue;
            var m = names.Match(stem);
            if (!m.Success) continue;
            name = m.Groups[1].Value;
            variant = m.Groups[2].Value;
        }
        if (preload != 0 || part == 0x7FFF || size > 16 * 1024 * 1024)
            throw new InvalidDataException($"Unsupported VPK storage for {stem}.");
        yield return new Entry(name, variant, part, offset, size, crc);
    }
}

static BitmapSource Decode(byte[] bytes, string name)
{
    int I32(int pos) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos));
    ushort U16(int pos) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos));
    if (U16(4) != 12) throw new InvalidDataException($"Unknown resource version: {name}");
    var start = checked(8 + I32(8));
    for (var i = 0; i < I32(12); i++)
    {
        var block = checked(start + i * 12);
        if (!bytes.AsSpan(block, 4).SequenceEqual("DATA"u8)) continue;
        var pos = checked(block + 4 + I32(block + 4));
        int w = U16(pos + 20), h = U16(pos + 22);
        int levels = bytes[pos + 27];
        int format = bytes[pos + 26];
        if (U16(pos) != 1 || U16(pos + 24) != 1 || format is not (28 or 2) ||
            w == 0 || h == 0 || levels is < 1 or > 16)
            throw new InvalidDataException($"Unsupported texture format: {name}");
        // Raw BGRA8888 uses four bytes per pixel. BC3 stores a full 16-byte block
        // even for partial 4x4 tiles at the edges of a small mip level.
        int Size(int x, int y) => format == 2 ? checked(((x+3)/4) * ((y+3)/4) * 16) : checked(x*y*4);
        // Raw mips follow the resource blocks in ascending resolution order.
        int top = I32(0);
        for (int level = levels - 1; level > 0; level--)
            top = checked(top + Size(Math.Max(1,w >> level), Math.Max(1,h >> level)));
        if (top < 0 || checked(top + Size(w,h)) != bytes.Length)
            throw new InvalidDataException($"Unexpected mip layout: {name}");
        if (format == 2)
        {
            if (bytes.AsSpan(0, I32(0)).IndexOf("YCoCg"u8) < 0)
                throw new InvalidDataException($"Unrecognized BC3 color encoding: {name}");
            return DecodeBc3(bytes.AsSpan(top), w, h);
        }
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null,
            bytes.AsSpan(top).ToArray(), w * 4);
    }
    throw new InvalidDataException($"Missing DATA block: {name}");
}

// Feed the top BC3 mip to the Windows Imaging Component DDS decoder.
static BitmapSource DecodeBc3(ReadOnlySpan<byte> blocks, int width, int height)
{
    using var dds = new MemoryStream(128 + blocks.Length);
    using var writer = new BinaryWriter(dds, Encoding.UTF8, leaveOpen: true);
    writer.Write("DDS "u8);
    writer.Write(124);
    writer.Write(0x81007); // caps, size, pixel format, linear size
    writer.Write(height);
    writer.Write(width);
    writer.Write(blocks.Length);
    dds.Position = 76;
    writer.Write(32); // DDS_PIXELFORMAT
    writer.Write(4);
    writer.Write("DXT5"u8);
    dds.Position = 108;
    writer.Write(0x1000); // DDSCAPS_TEXTURE
    dds.Position = 128;
    writer.Write(blocks);
    dds.Position = 0;
    BitmapSource bitmap = BitmapDecoder.Create(dds, BitmapCreateOptions.PreservePixelFormat,
        BitmapCacheOption.OnLoad).Frames[0];
    if (bitmap.Format != PixelFormats.Bgra32)
        bitmap = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
    // WIC has unpacked the BC3 blocks, but Source 2 stores Y in the alpha
    // channel and scaled Co/Cg in red/green. The final icon is opaque.
    var pixels = new byte[checked(width * height * 4)];
    bitmap.CopyPixels(pixels, width * 4, 0);
    for (int i = 0; i < pixels.Length; i += 4)
    {
        int scale = 1 + (pixels[i] >> 3);
        int cg = (pixels[i + 1] - 128) / scale;
        int co = (pixels[i + 2] - 128) / scale;
        int y = pixels[i + 3];
        pixels[i]     = (byte)Math.Clamp(y - cg - co, 0, 255);
        pixels[i + 1] = (byte)Math.Clamp(y + cg, 0, 255);
        pixels[i + 2] = (byte)Math.Clamp(y - cg + co, 0, 255);
        pixels[i + 3] = 255;
    }
    return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
}

record Entry(string Name, string Variant, ushort Archive, uint Offset, uint Size, uint Crc);
