// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;

namespace LinuxMadeSane.Web.Services;

public enum CeChannel { Stable, Preview }

public sealed class ApplicationReleaseChannel(string path)
{
    private readonly object checkpointLock = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CeChannel Read()
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<ChannelState>(File.ReadAllText(path), Json)
                is { Channel: "preview", PreviewConfirmed: true } ? CeChannel.Preview : CeChannel.Stable;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return CeChannel.Stable; }
    }

    public async Task SaveAsync(CeChannel channel, bool previewConfirmed, CancellationToken token)
    {
        if (channel == CeChannel.Preview && !previewConfirmed)
            throw new InvalidOperationException("Confirm the Preview terms before saving.");
        var state = new ChannelState(Name(channel), channel == CeChannel.Preview);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state, Json), token);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static string Name(CeChannel channel) => channel switch
    {
        CeChannel.Stable => "stable",
        CeChannel.Preview => "preview",
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    // Independent of channel selection, so switching away and back retains replay protection.
    internal void Remember(CeChannel channel, long sequence, string hash)
    {
        var file = path + "." + Name(channel) + ".checkpoint";
        lock (checkpointLock)
        {
            if (File.Exists(file))
            {
                var last = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(file), Json)
                    ?? throw new InvalidDataException("Invalid release checkpoint.");
                if (last.Sequence > sequence || last.Sequence == sequence && hash != last.Hash)
                    throw new InvalidDataException("This update list is older than the last check or has been replaced.");
                if (sequence == last.Sequence) return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new Checkpoint(sequence, hash), Json));
                File.Move(temporary, file, true);
            }
            finally { File.Delete(temporary); }
        }
    }

    private sealed record ChannelState(string Channel, bool PreviewConfirmed);
    private sealed record Checkpoint(long Sequence, string Hash);
}
