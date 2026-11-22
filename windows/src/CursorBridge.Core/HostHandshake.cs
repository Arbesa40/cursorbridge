using System.Buffers.Binary;
using System.Net;
using System.Runtime.Versioning;
using CursorBridge.Protocol;

namespace CursorBridge.Core;

// Pending pairing shown to the user
public sealed class PairingRequest
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PairingRequest(string deviceName, string sas, EndPoint? remote)
    {
        DeviceName = deviceName;
        Sas = sas;
        Remote = remote;
    }

    public string DeviceName { get; }
    public string Sas { get; }
    public EndPoint? Remote { get; }
    public string FormattedSas => Sas.Length == 6 ? $"{Sas[..3]} {Sas[3..]}" : Sas;

    public Task<bool> Decision => _decision.Task;
    public bool IsPending => !_decision.Task.IsCompleted;

    public bool Accept() => _decision.TrySetResult(true);
    public bool Reject() => _decision.TrySetResult(false);
    internal void Cancel() => _decision.TrySetResult(false);
}

internal sealed record HandshakeResult(int SessionId, byte[] DeviceId, string DeviceName, SessionKeys Keys, bool NewlyPaired);

// Host side of the pairing and resume handshake
[SupportedOSPlatform("windows")]
internal sealed class HostHandshake(
    HostIdentity identity,
    PairedDeviceStore store,
    Func<byte[], bool> isBusyFor,
    Func<PairingRequest, bool> presentPairing,
    Action<string> log)
{
    public async Task<HandshakeResult?> RunAsync(ControlChannel ch, EndPoint? remote, CancellationToken ct)
    {
        var first = await ch.ReceiveAsync(ProtocolConstants.HandshakeStepTimeout, ct).ConfigureAwait(false);
        if (first is not HelloMessage hello)
            return await RejectAsync(ch, ErrorCode.BadMessage, "expected HELLO").ConfigureAwait(false);
        if (hello.Version != ProtocolConstants.Version)
            return await RejectAsync(ch, ErrorCode.VersionMismatch, $"host speaks v{ProtocolConstants.Version}, phone v{hello.Version}").ConfigureAwait(false);
        if (isBusyFor(hello.DeviceId))
            return await RejectAsync(ch, ErrorCode.Busy, "another phone is connected").ConfigureAwait(false);

        var hostNonce = CryptoUtil.RandomBytes(ProtocolConstants.NonceLength);
        var sessionId = BinaryPrimitives.ReadInt32BigEndian(CryptoUtil.RandomBytes(4));
        byte[] psk;
        var newlyPaired = false;

        if (hello.Mode == HelloMode.Resume)
        {
            var targetsOtherHost = hello.KnownHostId.Any(b => b != 0) && !hello.KnownHostId.AsSpan().SequenceEqual(identity.HostId);
            var device = targetsOtherHost ? null : store.Find(hello.DeviceId);
            if (device == null)
                return await RejectAsync(ch, ErrorCode.UnknownDevice, "this PC has no pairing for the device").ConfigureAwait(false);
            psk = device.Psk;
            await ch.SendAsync(new ResumeAcceptedMessage(identity.HostId, identity.HostName, hostNonce, sessionId), ct).ConfigureAwait(false);
        }
        else
        {
            var paired = await PairAsync(ch, hello, hostNonce, sessionId, remote, ct).ConfigureAwait(false);
            if (paired == null) return null;
            psk = paired;
            newlyPaired = true;
        }

        var keys = SessionKeys.Derive(psk, hello.Nonce, hostNonce, hello.DeviceId, identity.HostId);
        ch.EnableEncryption(keys.ControlHostToPhone, ProtocolConstants.DirHostToPhone, keys.ControlPhoneToHost, ProtocolConstants.DirPhoneToHost, sessionId);
        await ch.SendAsync(SessionReadyMessage.Instance, ct).ConfigureAwait(false);
        Message ready;
        try
        {
            ready = await ch.ReceiveAsync(ProtocolConstants.HandshakeStepTimeout, ct).ConfigureAwait(false);
        }
        catch (AuthenticationException)
        {
            log($"{remote.Describe()}: session authentication failed for '{hello.DeviceName}' (stale or forged pairing key)");
            return null;
        }
        if (ready is not SessionReadyMessage) return null;

        if (newlyPaired) store.Upsert(new PairedDevice(hello.DeviceId, hello.DeviceName, psk, DateTimeOffset.UtcNow));
        return new HandshakeResult(sessionId, hello.DeviceId, hello.DeviceName, keys, newlyPaired);
    }

    private async Task<byte[]?> PairAsync(ControlChannel ch, HelloMessage hello, byte[] hostNonce, int sessionId, EndPoint? remote, CancellationToken ct)
    {
        using var keyPair = P256KeyPair.Generate();
        await ch.SendAsync(new PairCommitMessage(identity.HostId, identity.HostName, hostNonce, PairingMath.Commitment(keyPair.EncodedPublicKey)), ct)
            .ConfigureAwait(false);
        if (await ch.ReceiveAsync(ProtocolConstants.HandshakeStepTimeout, ct).ConfigureAwait(false) is not PairPublicKeyMessage phoneKey)
            return await RejectBytesAsync(ch, ErrorCode.BadMessage, "expected PAIR_PUBLIC_KEY").ConfigureAwait(false);
        await ch.SendAsync(new PairRevealMessage(keyPair.EncodedPublicKey), ct).ConfigureAwait(false);

        byte[] shared;
        try
        {
            shared = keyPair.Agree(phoneKey.PublicKey);
        }
        catch (ProtocolException e)
        {
            return await RejectBytesAsync(ch, ErrorCode.BadMessage, e.Message).ConfigureAwait(false);
        }
        var transcript = PairingMath.Transcript(hello.DeviceId, identity.HostId, hello.Nonce, hostNonce, phoneKey.PublicKey, keyPair.EncodedPublicKey);
        var candidate = PairingMath.Psk(shared, transcript);
        var request = new PairingRequest(hello.DeviceName, PairingMath.Sas(transcript), remote);

        if (!presentPairing(request))
            return await RejectBytesAsync(ch, ErrorCode.PairingRejected, "this PC is not accepting new pairings").ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = Task.Delay(ProtocolConstants.PairingTimeout, deadline.Token);
        var phoneTask = ch.ReceiveAsync(ct);
        try
        {
            var firstDone = await Task.WhenAny(request.Decision, phoneTask, timeout).ConfigureAwait(false);
            if (firstDone == timeout)
                return await RejectBytesAsync(ch, ErrorCode.PairingTimeout, "pairing timed out").ConfigureAwait(false);

            if (firstDone == request.Decision)
            {
                if (!request.Decision.Result)
                {
                    await SendErrorAsync(ch, ErrorCode.PairingRejected, "rejected on the PC").ConfigureAwait(false);
                    await Task.WhenAny(phoneTask, Task.Delay(TimeSpan.FromSeconds(2), ct)).ConfigureAwait(false);
                    return null;
                }
                if (await Task.WhenAny(phoneTask, timeout).ConfigureAwait(false) == timeout)
                    return await RejectBytesAsync(ch, ErrorCode.PairingTimeout, "pairing timed out").ConfigureAwait(false);
            }

            if (await phoneTask.ConfigureAwait(false) is not PairConfirmMessage confirm)
                return await RejectBytesAsync(ch, ErrorCode.BadMessage, "expected PAIR_CONFIRM").ConfigureAwait(false);
            if (!confirm.Accepted)
            {
                log($"{remote.Describe()}: '{hello.DeviceName}' rejected the pairing code");
                return null;
            }
            if (request.IsPending && await Task.WhenAny(request.Decision, timeout).ConfigureAwait(false) == timeout)
                return await RejectBytesAsync(ch, ErrorCode.PairingTimeout, "pairing timed out").ConfigureAwait(false);
            if (!request.Decision.Result)
                return await RejectBytesAsync(ch, ErrorCode.PairingRejected, "rejected on the PC").ConfigureAwait(false);
            if (!CryptoUtil.FixedTimeEquals(confirm.Mac, PairingMath.PhoneConfirmMac(candidate, transcript)))
                return await RejectBytesAsync(ch, ErrorCode.AuthFailed, "phone confirmation MAC invalid").ConfigureAwait(false);

            await ch.SendAsync(new PairResultMessage(true, PairingMath.HostConfirmMac(candidate, transcript), sessionId), ct).ConfigureAwait(false);
            return candidate;
        }
        finally
        {
            request.Cancel();
            deadline.Cancel();
        }
    }

    private async Task<HandshakeResult?> RejectAsync(ControlChannel ch, ErrorCode code, string text)
    {
        await SendErrorAsync(ch, code, text).ConfigureAwait(false);
        return null;
    }

    private async Task<byte[]?> RejectBytesAsync(ControlChannel ch, ErrorCode code, string text)
    {
        await SendErrorAsync(ch, code, text).ConfigureAwait(false);
        return null;
    }

    private async Task SendErrorAsync(ControlChannel ch, ErrorCode code, string text)
    {
        log($"handshake rejected: {code} ({text})");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ch.SendAsync(new HandshakeErrorMessage(code, text), cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
}
