namespace Quadrant.Transport.Discovery;

/// <summary>The DNS-SD service a host advertises: its type and the keys of its TXT record.</summary>
public static class ServiceDiscovery
{
    public const string ServiceType = "_quadrant._udp.local";

    public const string VersionKey = "v";
    public const string NameKey = "name";
    public const string FingerprintKey = "fp";

    /// <summary>"1" while the host accepts PIN pairing.</summary>
    public const string PairingKey = "pair";

    /// <summary>DNS_REQUEST_PENDING: an asynchronous DNS service call started.</summary>
    internal const int RequestPending = 9506;

    /// <summary>
    /// The instance label: the host's name, made unique by the start of its fingerprint. A label is at most 63 bytes
    /// and cannot contain dots.
    /// </summary>
    public static string InstanceName(string hostName, string fingerprint)
    {
        var name = hostName.Replace('.', '-');
        if (name.Length > 40)
            name = name[..40];

        return $"{name} {fingerprint[..Math.Min(8, fingerprint.Length)]}";
    }
}
