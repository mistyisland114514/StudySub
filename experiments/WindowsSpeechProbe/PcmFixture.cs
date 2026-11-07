using System.Text;

internal static class PcmFixture
{
    public static ushort[] Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.ASCII);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Expected RIFF WAV.");
        reader.ReadUInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Expected WAVE.");
        bool formatValid = false;
        byte[]? data = null;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var chunk = new string(reader.ReadChars(4));
            var length = reader.ReadUInt32();
            if (length > reader.BaseStream.Length - reader.BaseStream.Position) throw new InvalidDataException("Truncated WAV.");
            var next = reader.BaseStream.Position + length;
            if (chunk == "fmt ")
            {
                if (length < 16) throw new InvalidDataException("Invalid WAV format.");
                var encoding = reader.ReadUInt16(); var channels = reader.ReadUInt16(); var rate = reader.ReadUInt32();
                reader.ReadUInt32(); var blockAlign = reader.ReadUInt16(); var bits = reader.ReadUInt16();
                formatValid = encoding == 1 && channels == 1 && rate == 16000 && blockAlign == 2 && bits == 16;
            }
            else if (chunk == "data")
            {
                if (length > 16000 * 2 * 30 || length % 2 != 0) throw new InvalidDataException("Expected at most 30 seconds of whole PCM16 samples.");
                data = reader.ReadBytes((int)length);
            }
            reader.BaseStream.Position = next + (length % 2);
        }
        if (!formatValid || data is null || data.Length == 0) throw new InvalidDataException("Expected nonempty mono 16kHz PCM16 fixture.");
        var samples = new ushort[data.Length / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = (ushort)(data[2*i] | data[2*i+1] << 8);
        return samples; // API takes UInt16; preserve signed PCM bit patterns.
    }
}
