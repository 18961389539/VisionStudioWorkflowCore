using System.IO.Ports;

namespace VisionStudio.Engine.Device;

/// <summary>
/// 串口的最小传输抽象：让 device.serialPort 的协议帧、超时与流控逻辑可以在无真实串口硬件的 CI
/// 上用内存环回（loopback）验证；宿主默认使用 <see cref="SystemSerialTransportFactory"/>。
/// </summary>
public interface ISerialTransport : IDisposable
{
    string PortName { get; }
    bool IsOpen { get; }
    int ReadTimeout { get; set; }
    int WriteTimeout { get; set; }
    void Open();
    void Close();
    void DiscardInBuffer();
    int Read(byte[] buffer, int offset, int count);
    void Write(byte[] buffer, int offset, int count);
}

public sealed record SerialTransportSettings(
    string PortName,
    int BaudRate,
    Parity Parity,
    int DataBits,
    StopBits StopBits,
    Handshake Handshake,
    bool DtrEnable,
    bool RtsEnable,
    int ReadTimeout,
    int WriteTimeout);

public interface ISerialTransportFactory
{
    ISerialTransport Create(SerialTransportSettings settings);
}

/// <summary>真实串口实现：与旧实现一致地配置 DTR/RTS、流控与读写超时。</summary>
public sealed class SystemSerialTransportFactory : ISerialTransportFactory
{
    public ISerialTransport Create(SerialTransportSettings settings) => new SystemSerialTransport(settings);
}

internal sealed class SystemSerialTransport : ISerialTransport
{
    private readonly SerialPort _port;
    private readonly Handshake _handshake;
    private readonly bool _dtrEnable;
    private readonly bool _rtsEnable;

    public SystemSerialTransport(SerialTransportSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _port = new SerialPort(settings.PortName, settings.BaudRate, settings.Parity, settings.DataBits, settings.StopBits);
        _handshake = settings.Handshake;
        _dtrEnable = settings.DtrEnable;
        _rtsEnable = settings.RtsEnable;
        ReadTimeout = settings.ReadTimeout;
        WriteTimeout = settings.WriteTimeout;
    }

    public string PortName => _port.PortName;
    public bool IsOpen => _port.IsOpen;

    public int ReadTimeout
    {
        get => _port.ReadTimeout;
        set => _port.ReadTimeout = value;
    }

    public int WriteTimeout
    {
        get => _port.WriteTimeout;
        set => _port.WriteTimeout = value;
    }

    public void Open()
    {
        _port.Handshake = _handshake;
        _port.DtrEnable = _dtrEnable;
        _port.RtsEnable = _rtsEnable;
        _port.ReadTimeout = ReadTimeout;
        _port.WriteTimeout = WriteTimeout;
        _port.Open();
    }

    public void Close()
    {
        if (_port.IsOpen) _port.Close();
    }

    public void DiscardInBuffer() => _port.DiscardInBuffer();
    public int Read(byte[] buffer, int offset, int count) => _port.Read(buffer, offset, count);
    public void Write(byte[] buffer, int offset, int count) => _port.Write(buffer, offset, count);
    public void Dispose() => _port.Dispose();
}
