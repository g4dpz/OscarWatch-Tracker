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

    /// <summary>True when the transport supports an auxiliary network audio stream (RS-BA1 UDP audio).</summary>
    bool SupportsAudioStream => false;

    /// <summary>Raised on the audio UDP receive thread when a 48 kHz mono PCM16LE audio chunk arrives.</summary>
    event Action<ReadOnlyMemory<byte>>? RxAudioPcmReceived
    {
        add { }
        remove { }
    }

    /// <summary>Open or close the auxiliary network receive audio stream without interrupting CI-V CAT.</summary>
    bool SetAudioStreamEnabled(bool enabled) => false;

    /// <summary>Open or close the transmit side of the auxiliary network audio stream.</summary>
    bool SetTxAudioStreamEnabled(bool enabled) => false;

    /// <summary>Send one 48 kHz mono PCM16LE transmit audio buffer over the auxiliary network audio stream.</summary>
    bool SendTxAudioPcm(ReadOnlySpan<byte> pcmBytes) => false;

    void Open();

    byte[] WriteCommand(ReadOnlySpan<byte> body, int postDelayMs = 50);

    void SetHandshakeLine(bool useRts, bool assert);
}
