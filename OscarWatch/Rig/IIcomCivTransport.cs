namespace OscarWatch.Rig;

internal interface IIcomCivTransport : IDisposable
{
    bool IsOpen { get; }

    /// <summary>True when the transport continuously frames and dispatches unsolicited CI-V streams (e.g. LAN scope).</summary>
    bool SupportsUnsolicitedFrames => false;

    /// <summary>Raised on the receive thread when an unsolicited CI-V frame (such as <c>27 00</c> scope data) arrives.</summary>
    event Action<byte[]>? UnsolicitedFrameReceived
    {
        add { }
        remove { }
    }

    void Open();

    byte[] WriteCommand(ReadOnlySpan<byte> body, int postDelayMs = 50);

    void SetHandshakeLine(bool useRts, bool assert);
}
