using System;
using System.IO.Ports;
using NModbus.IO;

namespace IntelliData.Solutions.Modbus;

/// <summary>
/// Simple wrapper to bridge <see cref="SerialPort"/> with <see cref="IStreamResource"/>.
/// </summary>
internal sealed class SerialPortStreamResource : IStreamResource
{
    private readonly SerialPort _serialPort;

    public SerialPortStreamResource(SerialPort serialPort)
    {
        _serialPort = serialPort ?? throw new ArgumentNullException(nameof(serialPort));
    }

    public int InfiniteTimeout => SerialPort.InfiniteTimeout;

    public int ReadTimeout
    {
        get => _serialPort.ReadTimeout;
        set => _serialPort.ReadTimeout = value;
    }

    public int WriteTimeout
    {
        get => _serialPort.WriteTimeout;
        set => _serialPort.WriteTimeout = value;
    }

    public void DiscardInBuffer() => _serialPort.DiscardInBuffer();

    public int Read(byte[] buffer, int offset, int count) => _serialPort.Read(buffer, offset, count);

    public void Write(byte[] buffer, int offset, int count) => _serialPort.Write(buffer, offset, count);

    public void Dispose()
    {
        // SerialPort 生命周期由调用方管理，此处不做释放以避免重复关闭。
    }
}
