using System.IO;

namespace NebulaeModel.Networking;

internal static class PlanetRuntimeSnapshot
{
    // Matches PlanetData.ExportRuntime in the supported game. Generating terrain does not contribute
    // to this format; hasModData=false means an untouched planet, avoiding allocating/compressing 80,802 zero bytes.
    public static byte[] Export(PlanetData planet)
    {
        var modifications = planet.data?.modData ?? planet.modData;
        var length = checked((planet.precision + 1) * (planet.precision + 1) * 2);
        if (modifications != null && modifications.Length != length)
            throw new InvalidDataException($"Invalid terrain modifications on planet {planet.id}");
        using var writer = new BinaryUtils.Writer();
        var bw = writer.BinaryWriter;
        if (modifications == null)
        {
            bw.Write(false);
        }
        else
        {
            bw.Write(true);
            bw.Write(length);
            bw.Write(modifications);
        }
        bw.Write(0);
        bw.Write(0);
        return writer.CloseAndGetBytes();
    }

    public static void Import(PlanetData planet, BinaryReader br)
    {
        var hasModData = br.ReadBoolean();
        if (hasModData)
        {
            var length = br.ReadInt32();
            var expected = checked((planet.precision + 1) * (planet.precision + 1) * 2);
            if (length != expected)
                throw new InvalidDataException($"Invalid terrain modification length on planet {planet.id}");
            var modData = br.ReadBytes(length);
            if (modData.Length != length)
                throw new EndOfStreamException($"Truncated terrain modifications on planet {planet.id}");
            planet.modData = modData;
            if (planet.data != null) planet.data.modData = modData;
        }
        else
        {
            var length = checked((planet.precision + 1) * (planet.precision + 1) * 2);
            var modData = new byte[length];
            planet.modData = modData;
            if (planet.data != null) planet.data.modData = modData;
        }
        // Skip native trailing runtime counts (always 0 in snapshot).
        _ = br.ReadInt32();
        _ = br.ReadInt32();
    }
}
