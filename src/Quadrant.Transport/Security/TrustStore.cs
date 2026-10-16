using System.Globalization;

namespace Quadrant.Transport.Security;

public sealed record TrustedPeer(string Fingerprint, string Name, DateTimeOffset Paired);

/// <summary>
/// The certificates a host or client trusts after pairing, kept in a text file with one tab-separated
/// "fingerprint, name, paired time" line per peer. Thread-safe.
/// </summary>
public sealed class TrustStore
{
    private readonly string? _path;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TrustedPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="path">The file to load and save; null keeps the store in memory.</param>
    public TrustStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path))
            return;

        foreach (var line in File.ReadAllLines(path))
        {
            var fields = line.Split('\t');
            if (fields.Length >= 3 && DateTimeOffset.TryParse(fields[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var paired))
                _peers[fields[0]] = new TrustedPeer(fields[0], fields[1], paired);
        }
    }

    public IReadOnlyList<TrustedPeer> Peers
    {
        get
        {
            lock (_lock)
                return [.. _peers.Values];
        }
    }

    public bool TryGet(string fingerprint, out TrustedPeer peer)
    {
        lock (_lock)
            return _peers.TryGetValue(fingerprint, out peer!);
    }

    public void Add(string fingerprint, string name)
    {
        lock (_lock)
        {
            _peers[fingerprint] = new TrustedPeer(fingerprint, name.Replace('\t', ' ').Replace('\n', ' '), DateTimeOffset.UtcNow);
            Save();
        }
    }

    public bool Remove(string fingerprint)
    {
        lock (_lock)
        {
            var removed = _peers.Remove(fingerprint);
            if (removed)
                Save();

            return removed;
        }
    }

    private void Save()
    {
        if (_path is null)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var lines = new List<string>(_peers.Count);
        foreach (var peer in _peers.Values)
            lines.Add($"{peer.Fingerprint}\t{peer.Name}\t{peer.Paired.ToString("O", CultureInfo.InvariantCulture)}");

        var temporary = _path + ".tmp";
        File.WriteAllLines(temporary, lines);
        File.Move(temporary, _path, overwrite: true);
    }
}
