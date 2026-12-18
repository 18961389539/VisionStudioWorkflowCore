using System.Text;
using VisionStudio.Engine.Hardware;

namespace VisionStudio.Engine.Device;

/// <summary>
/// 串口设备模拟器工厂（实现 <see cref="ISerialTransportFactory"/>）：
/// 无需物理 COM 口，即可让 <c>device.serialPort</c> 节点在 Windows 与 Linux CI 上完整跑通
/// 光源控制器 ASCII 协议、扫码器回环、分包接收、超时、网络/线路抖动与断线重连测试。
/// </summary>
public sealed class SimulatedSerialTransportFactory : ISerialTransportFactory
{
    private readonly Func<SerialTransportSettings, byte[], byte[]> _responder;
    private readonly NetworkFaultInjector _faults;
    private readonly int _chunkSize;

    public SimulatedSerialTransportFactory(
        Func<SerialTransportSettings, byte[], byte[]>? responder = null,
        NetworkFaultInjector? faultInjector = null,
        int chunkSize = 0)
    {
        _responder = responder ?? ((_, request) => request);
        _faults = faultInjector ?? new NetworkFaultInjector();
        _chunkSize = Math.Max(0, chunkSize);
    }

    public static SimulatedSerialTransportFactory ForLightController(
        SimulatedLightController controller,
        NetworkFaultInjector? faultInjector = null)
        => new(
            (_, bytes) => Encoding.ASCII.GetBytes(controller.ProcessAsciiCommand(Encoding.ASCII.GetString(bytes))),
            faultInjector);

    public ISerialTransport Create(SerialTransportSettings settings)
        => new SimulatedSerialTransport(settings, _responder, _faults, _chunkSize);
}

internal sealed class SimulatedSerialTransport(
    SerialTransportSettings settings,
    Func<SerialTransportSettings, byte[], byte[]> responder,
    NetworkFaultInjector faults,
    int chunkSize) : ISerialTransport
{
    private readonly Queue<byte> _rxQueue = new();
    private readonly object _gate = new();
    private bool _open;

    public string PortName => settings.PortName;
    public bool IsOpen { get { lock (_gate) return _open; } }
    public int ReadTimeout { get; set; } = settings.ReadTimeout;
    public int WriteTimeout { get; set; } = settings.WriteTimeout;

    public void Open()
    {
        faults.ApplyAsync($"Serial.Open({PortName})").GetAwaiter().GetResult();
        lock (_gate) _open = true;
    }

    public void Close()
    {
        lock (_gate)
        {
            _open = false;
            _rxQueue.Clear();
        }
    }

    public void DiscardInBuffer()
    {
        lock (_gate) _rxQueue.Clear();
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        faults.ApplyAsync($"Serial.Write({PortName})").GetAwaiter().GetResult();
        lock (_gate)
        {
            if (!_open) throw new InvalidOperationException($"Serial port '{PortName}' is closed.");
        }
        var payload = new byte[count];
        Buffer.BlockCopy(buffer, offset, payload, 0, count);
        var reply = responder(settings, payload);
        lock (_gate)
        {
            foreach (var b in reply) _rxQueue.Enqueue(b);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        faults.ApplyAsync($"Serial.Read({PortName})").GetAwaiter().GetResult();
        lock (_gate)
        {
            if (!_open) throw new InvalidOperationException($"Serial port '{PortName}' is closed.");
            if (_rxQueue.Count == 0)
                throw new TimeoutException($"Simulated serial port '{PortName}' read timed out after {ReadTimeout} ms.");
            var max = chunkSize > 0 ? Math.Min(count, chunkSize) : count;
            var read = 0;
            while (read < max && _rxQueue.Count > 0)
            {
                buffer[offset + read] = _rxQueue.Dequeue();
                read++;
            }
            return read;
        }
    }

    public void Dispose() => Close();
}
