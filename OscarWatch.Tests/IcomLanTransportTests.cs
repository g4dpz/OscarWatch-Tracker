using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;
using OscarWatch.Rig;

namespace OscarWatch.Tests;

[Collection(NetworkRadioCollection.Name)]
public sealed class IcomLanTransportTests
{
    private const int Ic9700Civ = 0xA2;

    private static readonly IcomLanTimings FastTimings = new()
    {
        HandshakeTimeoutMs = 300,
        HandshakeAttempts = 2,
        LoginTimeoutMs = 1000,
        StreamGrantTimeoutMs = 2000,
        PingIntervalMs = 200,
        LinkTimeoutMs = 1500,
        ReplyGraceMs = 300
    };

    [Fact]
    public void Passcode_shifts_each_character_by_its_position()
    {
        var encoded = IcomLanPackets.Passcode("ab");

        Assert.Equal(16, encoded.Length);
        Assert.Equal(0x38, encoded[0]);
        Assert.Equal(0x2E, encoded[1]);
        Assert.All(encoded[2..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Passcode_wraps_past_the_printable_range()
    {
        var encoded = IcomLanPackets.Passcode("a~");

        Assert.Equal(0x47, encoded[1]);
    }

    [Fact]
    public void Login_opens_civ_stream_and_reads_frequency()
    {
        using var radio = new FakeIcomLanRadio();
        using var transport = CreateTransport(radio);

        transport.Open();

        Assert.True(transport.IsOpen);
        Assert.Equal("IC-9700", transport.RadioName);
        Assert.Equal(1, radio.Logins);
        Assert.True(SpinWait.SpinUntil(() => radio.CivOpens == 1, TimeSpan.FromSeconds(2)));

        var reply = transport.WriteCommand([0x03], 0);

        Assert.Equal(145_900_000, IcomCivCodec.DecodeFrequencyFromResponse(reply));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x03, 0xFD }));
    }

    [Fact]
    public void Wrong_password_reports_login_rejected()
    {
        using var radio = new FakeIcomLanRadio();
        using var transport = new IcomLanTransport(
            "127.0.0.1", radio.ControlPort, radio.User, "wrong", Ic9700Civ, 0, FastTimings);

        var ex = Assert.Throws<IcomLanException>(transport.Open);

        Assert.Equal(IcomLanFailure.LoginRejected, ex.Failure);
        Assert.False(transport.IsOpen);
    }

    [Fact]
    public void Radio_in_use_by_another_client_reports_busy()
    {
        using var radio = new FakeIcomLanRadio { BusyClient = "SHACK-PC" };
        using var transport = CreateTransport(radio);

        var ex = Assert.Throws<IcomLanException>(transport.Open);

        Assert.Equal(IcomLanFailure.Busy, ex.Failure);
        Assert.Equal("SHACK-PC", ex.OtherClient);
    }

    [Fact]
    public void Silent_address_reports_no_reply()
    {
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)silent.LocalEndPoint!).Port;
        using var transport = new IcomLanTransport("127.0.0.1", port, "oscar", "secret", Ic9700Civ, 0, FastTimings);

        var ex = Assert.Throws<IcomLanException>(transport.Open);

        Assert.Equal(IcomLanFailure.NoReply, ex.Failure);
    }

    [Fact]
    public void Silent_radio_drops_the_link_and_reopen_logs_in_again()
    {
        using var radio = new FakeIcomLanRadio();
        using var transport = CreateTransport(radio);
        transport.Open();

        radio.Silent = true;
        Assert.True(SpinWait.SpinUntil(() => !transport.IsOpen, TimeSpan.FromSeconds(5)));
        Assert.Empty(transport.WriteCommand([0x03], 0));

        radio.Silent = false;
        transport.Open();

        Assert.True(transport.IsOpen);
        Assert.Equal(2, radio.Logins);
        Assert.Equal(145_900_000, IcomCivCodec.DecodeFrequencyFromResponse(transport.WriteCommand([0x03], 0)));
    }

    [Fact]
    public void Radio_disconnect_closes_the_session()
    {
        using var radio = new FakeIcomLanRadio();
        using var transport = CreateTransport(radio);
        transport.Open();

        radio.SendControlDisconnect();

        Assert.True(SpinWait.SpinUntil(() => !transport.IsOpen, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Dispose_sends_civ_close_token_remove_and_disconnect()
    {
        using var radio = new FakeIcomLanRadio();
        var transport = CreateTransport(radio);
        transport.Open();

        transport.Dispose();

        Assert.True(SpinWait.SpinUntil(
            () => radio.CivCloses == 1 && radio.TokenRemoves == 1 && radio.ControlDisconnects >= 1,
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Ic9700_driver_confirms_identity_over_the_network()
    {
        using var radio = new FakeIcomLanRadio { FrequencyHz = 435_800_000 };
        using var driver = new IcomIc9700Driver(
            () => CreateTransport(radio), $"127.0.0.1:{radio.ControlPort}", "A2", catDelayMs: 15);

        driver.Open();

        Assert.True(driver.IsConnected);
        Assert.True(driver.TryConfirmIdentity());
        Assert.Equal(435_800_000, driver.ReadFrequencyHz(RigVfo.Main));
    }

    [Fact]
    public void Network_driver_open_reports_connection_errors()
    {
        using var radio = new FakeIcomLanRadio();
        using var driver = new IcomIc705Driver(
            () => new IcomLanTransport("127.0.0.1", radio.ControlPort, radio.User, "wrong", 0xA4, 0, FastTimings),
            $"127.0.0.1:{radio.ControlPort}",
            "A4");

        var ex = Assert.Throws<IcomLanException>(driver.Open);

        Assert.Equal(IcomLanFailure.LoginRejected, ex.Failure);
        Assert.False(driver.IsConnected);
    }

    [Fact]
    public void Factory_builds_network_driver_for_lan_leg()
    {
        var endpoint = new RigEndpointSettings
        {
            Type = RigType.IcomIc7300,
            Connection = RigConnectionKind.Lan,
            NetworkHost = "192.168.1.60",
            NetworkPort = 50001,
            NetworkUser = "oscar",
            NetworkPassword = "secret",
            CivAddress = "94"
        };

        using var driver = RigDriverFactory.Create(endpoint);

        Assert.IsType<IcomIc7300Driver>(driver);
        Assert.Equal(RigType.IcomIc7300, driver.RigType);
        Assert.False(driver.IsConnected);
    }

    [Fact]
    public void Reply_frame_skips_broadcasts_and_echoes()
    {
        var buffer = new List<byte>
        {
            0xFE, 0xFE, 0x00, 0xA2, 0x00, 0x00, 0x00, 0x90, 0x45, 0x01, 0xFD,
            0xFE, 0xFE, 0xA2, 0xE0, 0x03, 0xFD,
            0xFE, 0xFE, 0xE0, 0xA2, 0x03, 0x00, 0x00, 0x90, 0x45, 0x01, 0xFD,
            0xFE, 0xFE, 0xE0
        };

        Assert.True(IcomLanTransport.TryTakeReplyFrame(buffer, 0xA2, out var frame));

        Assert.Equal(145_900_000, IcomCivCodec.DecodeFrequencyFromResponse(frame));
        Assert.Equal(new byte[] { 0xFE, 0xFE, 0xE0 }, buffer);
    }

    [Fact]
    public void Reply_frame_waits_for_a_complete_frame()
    {
        var buffer = new List<byte> { 0xFE, 0xFE, 0xE0, 0xA2, 0x03, 0x00 };

        Assert.False(IcomLanTransport.TryTakeReplyFrame(buffer, 0xA2, out _));
        Assert.Equal(6, buffer.Count);
    }

    [Fact]
    public void Build_frame_uses_the_network_controller_address()
    {
        Assert.Equal(
            new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x03, 0xFD },
            IcomLanTransport.BuildFrame(0xA2, [0x03]));
    }

    [Fact]
    public async Task Interleaved_scope_frames_stream_concurrently_without_disrupting_cat_reads()
    {
        using var radio = new FakeIcomLanRadio { FrequencyHz = 145_925_000 };
        using var driver = new IcomIc9700Driver(
            () => CreateTransport(radio), "127.0.0.1", "A2", catDelayMs: 0);

        driver.Open();
        Assert.True(driver.SupportsSpectrumScope);

        var received = new ConcurrentBag<IcomScopeFrame>();
        driver.ScopeFrameReceived += f => received.Add(f);

        Assert.True(driver.TrySetScopeDataOutput(true));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x10, 0x01, 0xFD }));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x11, 0x01, 0xFD }));

        var levels = Enumerable.Range(0, 475).Select(i => (byte)(i % 161)).ToArray();
        var scopePacket = IcomScopeCodecTests.BuildSinglePacketFrame(
            dest: 0x00,
            src: Ic9700Civ,
            receiver: IcomScopeReceiver.Main,
            mode: IcomScopeMode.Center,
            freq1Hz: 145_925_000,
            freq2Hz: 25_000,
            outOfRange: false,
            levels: levels);

        // Stream 15 unsolicited scope frames while simultaneously issuing CAT frequency reads.
        var sender = Task.Run(() =>
        {
            for (var i = 0; i < 15; i++)
            {
                radio.SendUnsolicitedCivFrame(scopePacket);
                Thread.Sleep(10);
            }
        });

        for (var i = 0; i < 5; i++)
        {
            var hz = driver.ReadFrequencyHz(RigVfo.Main);
            Assert.Equal(145_925_000, hz);
        }

        await sender.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(SpinWait.SpinUntil(() => received.Count >= 10, TimeSpan.FromSeconds(2)),
            $"Expected >= 10 scope frames, received {received.Count}");
        Assert.All(received, f =>
        {
            Assert.Equal(145_900_000, f.StartHz);
            Assert.Equal(145_950_000, f.EndHz);
            Assert.Equal(475, f.Levels.Length);
        });

        Assert.True(driver.TrySetScopeCenterSpanHz(IcomScopeReceiver.Main, 50_000));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x14, 0x00, 0x00, 0xFD }));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x15, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00, 0xFD }));

        Assert.True(driver.TrySetScopeDataOutput(false));
        Assert.Contains(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x11, 0x00, 0xFD }));
        Assert.DoesNotContain(radio.CivFrames, f => f.SequenceEqual(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27, 0x10, 0x00, 0xFD }));
    }

    [Fact]
    public void ExtractCompleteFrames_demuxes_fragmented_scope_and_cat_frames_cleanly()
    {
        var scopeFrame = IcomScopeCodecTests.BuildSinglePacketFrame(
            dest: 0xE0,
            src: Ic9700Civ,
            receiver: IcomScopeReceiver.Main,
            mode: IcomScopeMode.Fixed,
            freq1Hz: 145_800_000,
            freq2Hz: 146_000_000,
            outOfRange: false,
            levels: [10, 20, 30]);
        byte[] ackFrame = [0xFE, 0xFE, 0xE0, Ic9700Civ, 0xFB, 0xFD];

        var combined = scopeFrame.Concat(ackFrame).ToArray();
        var buffer = new List<byte>();
        var replies = new Queue<byte[]>();
        List<byte[]>? unsolicited = null;

        // Feed split across a frame boundary (first 10 bytes of scopeFrame).
        buffer.AddRange(combined[..10]);
        Assert.False(IcomLanTransport.ExtractCompleteFrames(buffer, Ic9700Civ, replies, 16, ref unsolicited));
        Assert.Null(unsolicited);
        Assert.Empty(replies);

        // Feed remaining bytes (rest of scopeFrame + ackFrame).
        buffer.AddRange(combined[10..]);
        Assert.True(IcomLanTransport.ExtractCompleteFrames(buffer, Ic9700Civ, replies, 16, ref unsolicited));
        Assert.NotNull(unsolicited);
        Assert.Single(unsolicited!);
        Assert.Equal(scopeFrame, unsolicited![0]);
        Assert.Single(replies);
        Assert.Equal(ackFrame, replies.Dequeue());
        Assert.Empty(buffer);
    }

    [Fact]
    public async Task Rx_audio_streams_on_demand_without_disrupting_cat_or_scope()
    {
        using var radio = new FakeIcomLanRadio { FrequencyHz = 145_950_000 };
        using var driver = new IcomIc9700Driver(
            () => CreateTransport(radio), "127.0.0.1", "A2", catDelayMs: 0);

        driver.Open();
        Assert.True(driver.SupportsRxAudio);
        Assert.Equal(0, radio.AudioHandshakes);

        var receivedAudioBytes = 0;
        driver.RxAudioPcmReceived += chunk => Interlocked.Add(ref receivedAudioBytes, chunk.Length);

        Assert.True(driver.TrySetRxAudioEnabled(true));
        Assert.True(SpinWait.SpinUntil(() => radio.AudioHandshakes >= 1, TimeSpan.FromSeconds(2)));

        var samplePcm = new byte[960];
        for (var i = 0; i < samplePcm.Length; i++)
            samplePcm[i] = (byte)(i & 0xFF);

        var sender = Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                radio.SendRxAudio(samplePcm);
                Thread.Sleep(5);
            }
        });

        for (var i = 0; i < 5; i++)
            Assert.Equal(145_950_000, driver.ReadFrequencyHz(RigVfo.Main));

        await sender.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref receivedAudioBytes) >= 10 * samplePcm.Length, TimeSpan.FromSeconds(2)),
            $"Expected >= {10 * samplePcm.Length} audio bytes, got {Volatile.Read(ref receivedAudioBytes)}");

        Assert.True(driver.TrySetRxAudioEnabled(false));
        Assert.True(SpinWait.SpinUntil(() => radio.AudioDisconnects >= 1, TimeSpan.FromSeconds(2)));

        // CAT remains fully operational after closing the audio stream.
        Assert.Equal(145_950_000, driver.ReadFrequencyHz(RigVfo.Main));
    }

    [Fact]
    public async Task Tx_audio_streams_concurrently_with_rx_audio_and_cat_and_respects_refcount()
    {
        using var radio = new FakeIcomLanRadio { FrequencyHz = 435_100_000 };
        using var driver = new IcomIc9700Driver(
            () => CreateTransport(radio), "127.0.0.1", "A2", catDelayMs: 0);

        driver.Open();
        Assert.True(driver.SupportsTxAudio);
        Assert.Equal(0, radio.AudioHandshakes);

        // Enable RX + TX concurrently: TX must reuse the already-open UDP audio stream without re-handshaking.
        Assert.True(driver.TrySetRxAudioEnabled(true));
        Assert.True(SpinWait.SpinUntil(() => radio.AudioHandshakes >= 1, TimeSpan.FromSeconds(2)));
        Thread.Sleep(25);
        var handshakesAfterRx = radio.AudioHandshakes;
        Assert.True(driver.TrySetTxAudioEnabled(true));
        Thread.Sleep(25);
        Assert.Equal(handshakesAfterRx, radio.AudioHandshakes);

        var txPcm = new byte[2800]; // Exceeds 1364-byte MTU, must chunk cleanly
        for (var i = 0; i < txPcm.Length; i++)
            txPcm[i] = (byte)((i * 7) & 0xFF);

        var rxReceivedBytes = 0;
        driver.RxAudioPcmReceived += chunk => Interlocked.Add(ref rxReceivedBytes, chunk.Length);
        var rxSender = Task.Run(() =>
        {
            var rxChunk = new byte[960];
            for (var i = 0; i < 10; i++)
            {
                radio.SendRxAudio(rxChunk);
                Thread.Sleep(5);
            }
        });

        Assert.True(driver.TrySendTxAudioPcm(txPcm));
        for (var i = 0; i < 4; i++)
            Assert.Equal(435_100_000, driver.ReadFrequencyHz(RigVfo.Main));

        await rxSender.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(SpinWait.SpinUntil(() => radio.ReceivedTxAudioBytes >= txPcm.Length, TimeSpan.FromSeconds(2)),
            $"Expected >= {txPcm.Length} TX audio bytes, received {radio.ReceivedTxAudioBytes}");
        Assert.Equal(txPcm.Length, radio.ReceivedTxAudioBytes);
        Assert.All(radio.ReceivedTxAudioChunks, chunk => Assert.True(chunk.Length <= IcomTxAudioFrameBuilder.MaxPayloadBytes));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rxReceivedBytes) >= 5 * 960, TimeSpan.FromSeconds(2)));

        // Disabling RX while TX is still active must NOT disconnect the shared audio stream.
        Assert.True(driver.TrySetRxAudioEnabled(false));
        Thread.Sleep(40);
        Assert.Equal(0, radio.AudioDisconnects);

        // Disabling TX as well closes the shared audio stream cleanly.
        Assert.True(driver.TrySetTxAudioEnabled(false));
        Assert.True(SpinWait.SpinUntil(() => radio.AudioDisconnects >= 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(435_100_000, driver.ReadFrequencyHz(RigVfo.Main));
    }

    [Fact]
    public void Rx_rf_gain_reads_and_writes_over_lan_civ()
    {
        using var radio = new FakeIcomLanRadio { RxRfGainLevel = 200 };
        using var driver = new IcomIc9700Driver(
            () => CreateTransport(radio), "127.0.0.1", "A2", catDelayMs: 0);

        driver.Open();
        Assert.True(driver.SupportsRxRfGain);
        Assert.True(driver.TryReadRxRfGainLevel(out var initial));
        Assert.Equal(200, initial);

        Assert.True(driver.TrySetRxRfGainLevel(128));
        Assert.Equal(128, radio.RxRfGainLevel);

        Assert.True(driver.TryReadRxRfGainLevel(out var updated));
        Assert.Equal(128, updated);
    }

    private static IcomLanTransport CreateTransport(FakeIcomLanRadio radio) =>
        new("127.0.0.1", radio.ControlPort, radio.User, radio.Password, Ic9700Civ, 0, FastTimings);

    /// <summary>Loopback stand-in for an Icom radio's network control and CI-V ports.</summary>
    private sealed class FakeIcomLanRadio : IDisposable
    {
        private const uint RadioSid = 0x0A0B0C0D;

        private readonly Endpoint _control;
        private readonly Endpoint _civ;
        private readonly Endpoint _audio;
        private readonly byte[] _authId = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60];
        private readonly byte[] _replyId = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        private volatile bool _disposed;
        private int _logins;
        private int _tokenRemoves;
        private int _controlDisconnects;
        private int _civOpens;
        private int _civCloses;
        private int _audioHandshakes;
        private int _audioDisconnects;
        private int _audioSendSeq;

        public FakeIcomLanRadio()
        {
            _control = new Endpoint();
            _civ = new Endpoint();
            _audio = new Endpoint();
            new Thread(() => Serve(_control, HandleControl)) { IsBackground = true }.Start();
            new Thread(() => Serve(_civ, HandleCiv)) { IsBackground = true }.Start();
            new Thread(() => Serve(_audio, HandleAudio)) { IsBackground = true }.Start();
        }

        public int ControlPort => _control.Port;
        public string User { get; init; } = "oscar";
        public string Password { get; init; } = "secret";
        public string? BusyClient { get; init; }
        public long FrequencyHz { get; init; } = 145_900_000;
        public int RxRfGainLevel { get; set; } = 255;
        public volatile bool Silent;
        public ConcurrentQueue<byte[]> CivFrames { get; } = new();
        public ConcurrentQueue<byte[]> ReceivedTxAudioChunks { get; } = new();
        private int _receivedTxAudioBytes;
        public int ReceivedTxAudioBytes => Volatile.Read(ref _receivedTxAudioBytes);
        public int Logins => Volatile.Read(ref _logins);
        public int TokenRemoves => Volatile.Read(ref _tokenRemoves);
        public int ControlDisconnects => Volatile.Read(ref _controlDisconnects);
        public int CivOpens => Volatile.Read(ref _civOpens);
        public int CivCloses => Volatile.Read(ref _civCloses);
        public int AudioHandshakes => Volatile.Read(ref _audioHandshakes);
        public int AudioDisconnects => Volatile.Read(ref _audioDisconnects);

        public void SendControlDisconnect() =>
            _control.Send(IcomLanPackets.Control(IcomLanPackets.TypeDisconnect, 0, RadioSid, _control.ClientSid));

        public void SendUnsolicitedCivFrame(byte[] civFrame)
        {
            var packet = IcomLanPackets.CivData(RadioSid, _civ.ClientSid, 0, civFrame);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), _civ.NextSeq());
            _civ.Send(packet);
        }

        public void SendRxAudio(ReadOnlySpan<byte> pcmBytes)
        {
            var sendSeq = (ushort)Interlocked.Increment(ref _audioSendSeq);
            var packet = IcomLanPackets.AudioData(RadioSid, _audio.ClientSid, sendSeq, pcmBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), _audio.NextSeq());
            _audio.Send(packet);
        }

        public void Dispose()
        {
            _disposed = true;
            _control.Socket.Dispose();
            _civ.Socket.Dispose();
            _audio.Socket.Dispose();
        }

        private void Serve(Endpoint endpoint, Action<Endpoint, byte[]> handleData)
        {
            var buffer = new byte[2048];
            while (!_disposed)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int read;
                try
                {
                    read = endpoint.Socket.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (Silent || read < IcomLanPackets.HeaderLength)
                    continue;

                var p = buffer.AsSpan(0, read).ToArray();
                if (read == IcomLanPackets.HeaderLength)
                {
                    HandleControlPacket(endpoint, p, from);
                    continue;
                }

                if (read == IcomLanPackets.PingLength && IcomLanPackets.IsType(p, IcomLanPackets.TypePing))
                {
                    if (p[0x10] == 0x00)
                    {
                        endpoint.Send(IcomLanPackets.Ping(
                            IcomLanPackets.Seq(p), RadioSid, endpoint.ClientSid, reply: true, p.AsSpan(0x11, 4)));
                    }

                    continue;
                }

                if (IcomLanPackets.IsType(p, IcomLanPackets.TypeData))
                    handleData(endpoint, p);
            }
        }

        private void HandleControlPacket(Endpoint endpoint, byte[] p, EndPoint from)
        {
            switch (p[4])
            {
                case IcomLanPackets.TypeAreYouThere:
                    endpoint.Client = from;
                    endpoint.ClientSid = IcomLanPackets.SenderId(p);
                    endpoint.Send(IcomLanPackets.Control(IcomLanPackets.TypeIAmHere, 0, RadioSid, endpoint.ClientSid));
                    break;
                case IcomLanPackets.TypeAreYouReady:
                    if (endpoint == _audio)
                        Interlocked.Increment(ref _audioHandshakes);
                    endpoint.Send(IcomLanPackets.Control(IcomLanPackets.TypeAreYouReady, 1, RadioSid, endpoint.ClientSid));
                    break;
                case IcomLanPackets.TypeDisconnect when endpoint == _control:
                    Interlocked.Increment(ref _controlDisconnects);
                    break;
                case IcomLanPackets.TypeDisconnect when endpoint == _audio:
                    Interlocked.Increment(ref _audioDisconnects);
                    break;
            }
        }

        private void HandleControl(Endpoint endpoint, byte[] p)
        {
            switch (p.Length)
            {
                case IcomLanPackets.LoginLength:
                {
                    Interlocked.Increment(ref _logins);
                    var reply = NewData(endpoint, IcomLanPackets.LoginReplyLength);
                    var ok = p.AsSpan(0x40, 16).SequenceEqual(IcomLanPackets.Passcode(User))
                        && p.AsSpan(0x50, 16).SequenceEqual(IcomLanPackets.Passcode(Password));
                    if (ok)
                        _authId.CopyTo(reply, 0x1A);
                    else
                        reply[0x30] = reply[0x31] = reply[0x32] = reply[0x33] = 0xFF;
                    endpoint.Send(reply);
                    break;
                }
                case IcomLanPackets.TokenLength when p[0x15] == IcomLanPackets.TokenRenew:
                {
                    var token = NewData(endpoint, IcomLanPackets.TokenLength);
                    token[0x15] = IcomLanPackets.TokenRenew;
                    endpoint.Send(token);

                    var caps = NewData(endpoint, IcomLanPackets.CapabilitiesLength);
                    _replyId.CopyTo(caps, 0x42);
                    Encoding.ASCII.GetBytes("IC-9700").CopyTo(caps, 0x52);
                    endpoint.Send(caps);

                    var status = NewData(endpoint, IcomLanPackets.StatusLength);
                    BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x42), (ushort)_civ.Port);
                    BinaryPrimitives.WriteUInt16BigEndian(status.AsSpan(0x46), (ushort)_audio.Port);
                    endpoint.Send(status);

                    if (BusyClient is not null)
                        endpoint.Send(ConnInfo(endpoint, BusyClient));
                    break;
                }
                case IcomLanPackets.TokenLength when p[0x15] == IcomLanPackets.TokenRemove:
                    Interlocked.Increment(ref _tokenRemoves);
                    break;
                case IcomLanPackets.ConnInfoLength:
                    endpoint.Send(ConnInfo(endpoint, IcomLanTransport.ClientName));
                    break;
            }
        }

        private void HandleCiv(Endpoint endpoint, byte[] p)
        {
            if (p.Length == 0x16 && p[0x10] == IcomLanPackets.CivOpenCloseMarker)
            {
                if (p[0x15] == 0x05)
                    Interlocked.Increment(ref _civOpens);
                else
                    Interlocked.Increment(ref _civCloses);
                return;
            }

            if (!IcomLanPackets.TryGetCivPayload(p, out var span))
                return;

            var frame = span.ToArray();
            CivFrames.Enqueue(frame);
            if (frame.Length < 6 || frame[3] != IcomLanPackets.ControllerAddress)
                return;

            byte[] reply;
            if (frame[4] == 0x03)
            {
                reply = [0xFE, 0xFE, 0xE0, frame[2], 0x03, .. IcomCivCodec.EncodeSetFrequencyHz(FrequencyHz)[1..], 0xFD];
            }
            else if (frame[4] == 0x14 && frame.Length >= 7 && frame[5] == 0x02)
            {
                if (frame.Length == 7)
                {
                    var (hi, lo) = IcomCivCodec.EncodeLevel255(RxRfGainLevel);
                    reply = [0xFE, 0xFE, 0xE0, frame[2], 0x14, 0x02, hi, lo, 0xFD];
                }
                else
                {
                    if (IcomCivCodec.DecodeRxRfGainFromResponse(frame) is { } parsed)
                        RxRfGainLevel = parsed;
                    reply = [0xFE, 0xFE, 0xE0, frame[2], 0xFB, 0xFD];
                }
            }
            else
            {
                reply = [0xFE, 0xFE, 0xE0, frame[2], 0xFB, 0xFD];
            }
            var packet = IcomLanPackets.CivData(RadioSid, endpoint.ClientSid, 0, reply);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), endpoint.NextSeq());
            endpoint.Send(packet);
        }

        private void HandleAudio(Endpoint endpoint, byte[] p)
        {
            _ = endpoint;
            if (IcomLanPackets.TryGetAudioPayload(p, out var payload) && payload.Length > 0)
            {
                ReceivedTxAudioChunks.Enqueue(payload.ToArray());
                Interlocked.Add(ref _receivedTxAudioBytes, payload.Length);
            }
        }

        private byte[] ConnInfo(Endpoint endpoint, string client)
        {
            var p = NewData(endpoint, IcomLanPackets.ConnInfoLength);
            _authId.CopyTo(p, 0x1A);
            p[0x60] = 0x01;
            Encoding.ASCII.GetBytes(client).CopyTo(p, 0x64);
            return p;
        }

        private static byte[] NewData(Endpoint endpoint, int length)
        {
            var p = new byte[length];
            IcomLanPackets.WriteHeader(p, IcomLanPackets.TypeData, endpoint.NextSeq(), RadioSid, endpoint.ClientSid);
            return p;
        }

        private sealed class Endpoint
        {
            private int _seq;

            public Endpoint()
            {
                Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    ReceiveTimeout = 200
                };
                if (OperatingSystem.IsWindows())
                    Socket.IOControl(-1744830452, [0, 0, 0, 0], null);
                Socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                Port = ((IPEndPoint)Socket.LocalEndPoint!).Port;
            }

            public Socket Socket { get; }
            public int Port { get; }
            public volatile EndPoint? Client;
            public uint ClientSid;

            public ushort NextSeq() => (ushort)Interlocked.Increment(ref _seq);

            public void Send(byte[] packet)
            {
                var client = Client;
                if (client is null)
                    return;
                try
                {
                    Socket.SendTo(packet, client);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }
        }
    }
}
