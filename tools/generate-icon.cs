// Optional: dotnet run --file tools/generate-icon.cs (from the repository root).
// The app and publish scripts use the checked-in assets and don't run this tool.
#:package Svg.Skia@5.2.5

using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using Svg.Skia;

string assets = Path.Combine("SimpleSync", "Assets");
using var svg = new SKSvg();
using var picture = svg.Load(Path.Combine(assets, "SimpleSync.svg"))
    ?? throw new InvalidDataException("Couldn't load the icon artwork.");
int[] sizes = [16, 24, 32, 48, 64, 128, 256, 512, 1024];
var images = new Dictionary<int, byte[]>();
foreach (int size in sizes)
{
    using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
    surface.Canvas.Clear(SKColors.Transparent);
    surface.Canvas.Scale(size / picture.CullRect.Width, size / picture.CullRect.Height);
    surface.Canvas.DrawPicture(picture);
    using var snapshot = surface.Snapshot();
    using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
    images.Add(size, png.ToArray());
}
File.WriteAllBytes(Path.Combine(assets, "SimpleSync.png"), images[256]);

// Modern ICO entries can contain independent PNGs; 0 in a dimension means 256.
using (var ico = new BinaryWriter(File.Create(Path.Combine(assets, "SimpleSync.ico"))))
{
    int[] entries = sizes.Where(size => size <= 256).ToArray();
    ico.Write((ushort)0);
    ico.Write((ushort)1);
    ico.Write((ushort)entries.Length);
    int offset = 6 + 16 * entries.Length;
    foreach (int size in entries)
    {
        ico.Write((byte)(size % 256));
        ico.Write((byte)(size % 256));
        ico.Write((ushort)0);
        ico.Write((ushort)1);
        ico.Write((ushort)32);
        ico.Write(images[size].Length);
        ico.Write(offset);
        offset += images[size].Length;
    }
    foreach (int size in entries) ico.Write(images[size]);
}

// ICNS sizes are big-endian and include the 8-byte chunk header.
using var icns = File.Create(Path.Combine(assets, "SimpleSync.icns"));
(string Type, int Size)[] chunks = [("icp4", 16), ("icp5", 32), ("icp6", 64),
    ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024)];
WriteHeader("icns", 8 + chunks.Sum(chunk => 8 + images[chunk.Size].Length));
foreach (var chunk in chunks)
{
    WriteHeader(chunk.Type, 8 + images[chunk.Size].Length);
    icns.Write(images[chunk.Size]);
}

void WriteHeader(string type, int length)
{
    icns.Write(Encoding.ASCII.GetBytes(type));
    Span<byte> bytes = stackalloc byte[4];
    BinaryPrimitives.WriteInt32BigEndian(bytes, length);
    icns.Write(bytes);
}
