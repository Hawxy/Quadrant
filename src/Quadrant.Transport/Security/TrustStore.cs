using System.Security.Cryptography.X509Certificates;

namespace Quadrant.Transport.Security;

public sealed record TrustedPeer(string Fingerprint, string Name);

/// <summary>The peers a host or client trusts after pairing, by certificate fingerprint. Thread-safe.</summary>
public abstract class TrustStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TrustedPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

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

    public void Add(X509Certificate certificate, string name)
    {
        var peer = new TrustedPeer(Identity.FingerprintOf(certificate), name.Replace('\t', ' ').Replace('\n', ' '));
        lock (_lock)
        {
            _peers[peer.Fingerprint] = peer;
            Added(certificate, peer);
        }
    }

    public bool Remove(string fingerprint)
    {
        lock (_lock)
        {
            var removed = _peers.Remove(fingerprint);
            if (removed)
                Removed(fingerprint);

            return removed;
        }
    }

    /// <summary>Adds a peer read from storage, from the constructor.</summary>
    protected void Load(TrustedPeer peer) => _peers[peer.Fingerprint] = peer;

    /// <summary>The peers, for saving; called under the lock.</summary>
    protected IEnumerable<TrustedPeer> Current => _peers.Values;

    /// <summary>Stores a new peer; called under the lock.</summary>
    protected abstract void Added(X509Certificate certificate, TrustedPeer peer);

    /// <summary>Forgets a peer; called under the lock.</summary>
    protected abstract void Removed(string fingerprint);
}

/// <summary>Peers in a text file with one tab-separated "fingerprint, name" line each, or in memory only.</summary>
public sealed class FileTrustStore : TrustStore
{
    private readonly string? _path;

    /// <param name="path">The file to load and save; null keeps the store in memory.</param>
    public FileTrustStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path))
            return;

        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Split('\t') is [var fingerprint, var name, ..])
                Load(new TrustedPeer(fingerprint, name));
        }
    }

    protected override void Added(X509Certificate certificate, TrustedPeer peer) => Save();

    protected override void Removed(string fingerprint) => Save();

    private void Save()
    {
        if (_path is null)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temporary = _path + ".tmp";
        File.WriteAllLines(temporary, Current.Select(peer => $"{peer.Fingerprint}\t{peer.Name}"));
        File.Move(temporary, _path, overwrite: true);
    }
}

/// <summary>
/// Peers kept as their certificates, named for the peer, in a certificate store of their own. Only SYSTEM and
/// Administrators can change a store of the local machine, so its list cannot be planted the way a file can.
/// </summary>
public sealed class CertificateTrustStore : TrustStore
{
    /// <summary>The store of the clients a host trusts.</summary>
    public const string HostClients = "Quadrant Clients";

    private readonly string _storeName;
    private readonly StoreLocation _location;

    public CertificateTrustStore(string storeName, StoreLocation location)
    {
        _storeName = storeName;
        _location = location;
        using var store = Open();
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
                Load(new TrustedPeer(Identity.FingerprintOf(certificate), certificate.FriendlyName));
        }
    }

    protected override void Added(X509Certificate certificate, TrustedPeer peer)
    {
        using var store = Open();
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        copy.FriendlyName = peer.Name;
        store.Add(copy);
    }

    protected override void Removed(string fingerprint)
    {
        using var store = Open();
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (string.Equals(Identity.FingerprintOf(certificate), fingerprint, StringComparison.OrdinalIgnoreCase))
                    store.Remove(certificate);
            }
        }
    }

    /// <summary>Creates the store on first use.</summary>
    private X509Store Open()
    {
        var store = new X509Store(_storeName, _location);
        store.Open(OpenFlags.ReadWrite);
        return store;
    }
}
