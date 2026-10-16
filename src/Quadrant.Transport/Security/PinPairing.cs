using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Quadrant.Protocol;
using Quadrant.Transport.Control;

namespace Quadrant.Transport.Security;

/// <summary>
/// Pairs a client with a host over an unauthenticated TLS connection using the six-digit PIN the host displays,
/// binding both certificate fingerprints as each side saw them. The PIN is proven one bit per round with hiding
/// commitments (the passkey-entry scheme of Bluetooth Secure Simple Pairing, with HMAC-SHA256): the host commits,
/// the client commits, the host opens, then the client opens. A side that sees a commitment fail stops before
/// opening its own. An active attacker must commit to each bit before it can learn it, so it passes all 20 rounds
/// with probability 2^-20, and a failed attempt reveals at most the bits before the failure. The host must
/// discard the PIN after any failed attempt.
/// </summary>
public static class PinPairing
{
    public const int PinBits = 20;
    public const int MaxPin = 1_000_000;

    private const int NonceLength = 16;
    private const byte HostRole = 1;
    private const byte ClientRole = 2;

    public static int NewPin() => RandomNumberGenerator.GetInt32(MaxPin);

    public static string Format(int pin) => pin.ToString("D6", CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out int pin) =>
        int.TryParse(text.Replace(" ", "", StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out pin) && pin < MaxPin;

    /// <summary>Runs the host's side; true when the client proved the same PIN over the same pair of certificates.</summary>
    public static async Task<bool> RunHostAsync(ControlChannel channel, int pin, string hostFingerprint, string clientFingerprint, CancellationToken cancellationToken)
    {
        for (var round = 0; round < PinBits; round++)
        {
            var bit = Bit(pin, round);
            var nonce = RandomNumberGenerator.GetBytes(NonceLength);
            await channel.SendAsync(new PairCommit(Commitment(HostRole, round, bit, nonce, hostFingerprint, clientFingerprint)), cancellationToken).ConfigureAwait(false);
            var clientCommit = await channel.ReceiveAsync<PairCommit>(cancellationToken).ConfigureAwait(false);
            await channel.SendAsync(new PairReveal(nonce), cancellationToken).ConfigureAwait(false);
            var clientReveal = await channel.ReceiveAsync<PairReveal>(cancellationToken).ConfigureAwait(false);
            if (!Matches(clientCommit.Commitment, ClientRole, round, bit, clientReveal.Nonce, hostFingerprint, clientFingerprint))
                return false;
        }

        return true;
    }

    /// <summary>Runs the client's side; false as soon as the host's commitment does not match the PIN.</summary>
    public static async Task<bool> RunClientAsync(ControlChannel channel, int pin, string hostFingerprint, string clientFingerprint, CancellationToken cancellationToken)
    {
        for (var round = 0; round < PinBits; round++)
        {
            var bit = Bit(pin, round);
            var hostCommit = await channel.ReceiveAsync<PairCommit>(cancellationToken).ConfigureAwait(false);
            var nonce = RandomNumberGenerator.GetBytes(NonceLength);
            await channel.SendAsync(new PairCommit(Commitment(ClientRole, round, bit, nonce, hostFingerprint, clientFingerprint)), cancellationToken).ConfigureAwait(false);
            var hostReveal = await channel.ReceiveAsync<PairReveal>(cancellationToken).ConfigureAwait(false);
            if (!Matches(hostCommit.Commitment, HostRole, round, bit, hostReveal.Nonce, hostFingerprint, clientFingerprint))
                return false;

            await channel.SendAsync(new PairReveal(nonce), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static int Bit(int pin, int round) => (pin >> (PinBits - 1 - round)) & 1;

    internal static byte[] Commitment(byte role, int round, int bit, ReadOnlySpan<byte> nonce, string hostFingerprint, string clientFingerprint)
    {
        var message = Encoding.ASCII.GetBytes($"quadrant-pair/1|{role}|{round}|{bit}|{hostFingerprint}|{clientFingerprint}");
        return HMACSHA256.HashData(nonce, message);
    }

    private static bool Matches(byte[] commitment, byte role, int round, int bit, byte[] nonce, string hostFingerprint, string clientFingerprint) =>
        nonce.Length == NonceLength && CryptographicOperations.FixedTimeEquals(commitment, Commitment(role, round, bit, nonce, hostFingerprint, clientFingerprint));
}
