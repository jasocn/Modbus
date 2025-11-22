using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Ports;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using IntelliData.Solutions.Protocols.Abstractions;
using NModbus;

namespace IntelliData.Solutions.Modbus;

/// <summary>
/// Modbus implementation of <see cref="IProtocolDriver"/> supporting TCP and RTU modes via NModbus.
/// </summary>
public sealed class ModbusProtocolDriver : IProtocolDriver, IDisposable
{
    private readonly object _syncRoot = new();
    private readonly ModbusFactory _factory = new();

    private TcpClient? _tcpClient;
    private SerialPort? _serialPort;
    private IModbusMaster? _master;

    private string _mode = "TCP";
    private string? _host = "127.0.0.1";
    private int _port = 502;
    private string? _serialPortName;
    private int _baudRate = 9600;
    private byte _unitId = 1;
    private int _readTimeoutMs = 2000;
    private int _writeTimeoutMs = 2000;

    public string Key => "modbus";

    public bool IsConnected
    {
        get
        {
            lock (_syncRoot)
            {
                return _master is not null &&
                       ((_serialPort is not null && _serialPort.IsOpen) ||
                        (_tcpClient is not null && _tcpClient.Connected));
            }
        }
    }

    public Task ConfigureAsync(Dictionary<string, object> settings, CancellationToken ct = default)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        lock (_syncRoot)
        {
            _mode = (TryGetString(settings, "Mode") ?? _mode).ToUpperInvariant();
            _host = TryGetString(settings, "Host") ?? _host;
            _port = TryGetInt(settings, "Port") ?? _port;
            _serialPortName = TryGetString(settings, "SerialPort") ?? _serialPortName;
            _baudRate = TryGetInt(settings, "BaudRate") ?? _baudRate;
            _unitId = (byte)Math.Clamp(TryGetInt(settings, "UnitId") ?? _unitId, 0, 255);
            _readTimeoutMs = TryGetInt(settings, "ReadTimeoutMs") ?? _readTimeoutMs;
            _writeTimeoutMs = TryGetInt(settings, "WriteTimeoutMs") ?? _writeTimeoutMs;

            // Reconfigure requires disconnect.
            _ = DisconnectInternalAsync();
        }

        return Task.CompletedTask;
    }

    public async Task<bool> EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (IsConnected)
        {
            return true;
        }

        await ConnectAsync(ct).ConfigureAwait(false);
        return IsConnected;
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        lock (_syncRoot)
        {
            _ = DisconnectInternalAsync();
        }

        return Task.CompletedTask;
    }

    public async Task<object?> ReadAsync(TagDescriptor tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tag);

        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Modbus master not connected.");
        }

        var address = tag.Address ?? throw new InvalidOperationException("Modbus tag requires address dictionary.");
        var master = GetMaster();

        var functionCode = TryGetInt(address, "FunctionCode") ?? 3;
        var unitId = (byte)Math.Clamp(TryGetInt(address, "UnitId") ?? _unitId, 0, 255);
        var register = (ushort)Math.Clamp(TryGetInt(address, "Address") ?? 0, 0, ushort.MaxValue);
        var length = (ushort)Math.Max(1, TryGetInt(address, "Length") ?? 1);
        var dataType = (address.TryGetValue("DataType", out var dt) ? dt?.ToString() : tag.Type)?.ToUpperInvariant() ?? "INT16";
        var scaleFactor = TryGetDouble(address, "ScaleFactor") ?? 1.0;
        var scaleOffset = TryGetDouble(address, "ScaleOffset") ?? 0.0;

        try
        {
            return functionCode switch
            {
                1 => master.ReadCoils(unitId, register, 1)[0],
                2 => master.ReadInputs(unitId, register, 1)[0],
                3 => ConvertRegisters(master.ReadHoldingRegisters(unitId, register, length), dataType, scaleFactor, scaleOffset),
                4 => ConvertRegisters(master.ReadInputRegisters(unitId, register, length), dataType, scaleFactor, scaleOffset),
                _ => throw new NotSupportedException($"Unsupported Modbus function code {functionCode} for read.")
            };
        }
        catch (Exception)
        {
            await DisconnectAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    public async Task WriteBoolAsync(Dictionary<string, object> address, bool value, CancellationToken ct = default)
    {
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Modbus master not connected.");
        }

        var master = GetMaster();
        var unitId = (byte)Math.Clamp(TryGetInt(address, "UnitId") ?? _unitId, 0, 255);
        var register = (ushort)Math.Clamp(TryGetInt(address, "Address") ?? 0, 0, ushort.MaxValue);
        var functionCode = TryGetInt(address, "FunctionCode") ?? 5;

        try
        {
            if (functionCode is 5 or 15)
            {
                master.WriteSingleCoil(unitId, register, value);
            }
            else
            {
                throw new NotSupportedException($"Modbus write only supports coil function codes 5 or 15 (received {functionCode}).");
            }
        }
        catch (Exception)
        {
            await DisconnectAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    public async Task PulseAsync(Dictionary<string, object> address, int pulseMs, CancellationToken ct = default)
    {
        await WriteBoolAsync(address, true, ct).ConfigureAwait(false);
        var delay = Math.Max(20, pulseMs);
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            // ignore cancellation during pulse delay
        }
        await WriteBoolAsync(address, false, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            _ = DisconnectInternalAsync();
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        lock (_syncRoot)
        {
            if (_master is not null)
            {
                return;
            }
        }

        if (string.Equals(_mode, "RTU", StringComparison.OrdinalIgnoreCase))
        {
            await ConnectRtuAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await ConnectTcpAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ConnectTcpAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_host))
        {
            throw new InvalidOperationException("Modbus TCP 配置缺少主机地址 (Host)。");
        }

        var client = new TcpClient();
        await client.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
        client.NoDelay = true;
        client.ReceiveTimeout = _readTimeoutMs;
        client.SendTimeout = _writeTimeoutMs;

        var master = _factory.CreateMaster(client);
        ConfigureTransport(master.Transport);

        lock (_syncRoot)
        {
            _tcpClient = client;
            _master = master;
        }
    }

    private async Task ConnectRtuAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_serialPortName))
        {
            throw new InvalidOperationException("Modbus RTU 配置缺少串口编号 (SerialPort)。");
        }

        var serial = new SerialPort(_serialPortName)
        {
            BaudRate = _baudRate,
            Parity = Parity.None,
            DataBits = 8,
            StopBits = StopBits.One,
            Handshake = Handshake.None,
            ReadTimeout = _readTimeoutMs,
            WriteTimeout = _writeTimeoutMs
        };

        serial.Open();
        await Task.Yield(); // honour async signature, ensure open completed

        var stream = new SerialPortStreamResource(serial)
        {
            ReadTimeout = _readTimeoutMs,
            WriteTimeout = _writeTimeoutMs
        };
        var transport = _factory.CreateRtuTransport(stream);
        ConfigureTransport(transport);
        var master = _factory.CreateMaster(transport);

        lock (_syncRoot)
        {
            _serialPort = serial;
            _master = master;
        }
    }

    private Task DisconnectInternalAsync()
    {
        _master?.Dispose();
        _master = null;

        if (_tcpClient is not null)
        {
            try { _tcpClient.Close(); }
            catch { /* ignore */ }
            _tcpClient = null;
        }

        if (_serialPort is not null)
        {
            try
            {
                if (_serialPort.IsOpen)
                {
                    _serialPort.Close();
                }
            }
            catch { /* ignore */ }
            _serialPort.Dispose();
            _serialPort = null;
        }

        return Task.CompletedTask;
    }

    private IModbusMaster GetMaster()
    {
        lock (_syncRoot)
        {
            return _master ?? throw new InvalidOperationException("Modbus master 未初始化，请先调用 ConfigureAsync/EnsureConnectedAsync");
        }
    }

    private void ConfigureTransport(IModbusTransport transport)
    {
        transport.ReadTimeout = _readTimeoutMs;
        transport.WriteTimeout = _writeTimeoutMs;
        transport.Retries = 1;
        transport.WaitToRetryMilliseconds = 200;
    }

    private static object? ConvertRegisters(IReadOnlyList<ushort> registers, string dataType, double scaleFactor, double scaleOffset)
    {
        object value = dataType switch
        {
            "BOOL" => registers[0] != 0,
            "INT16" => unchecked((short)registers[0]),
            "UINT16" => registers[0],
            "INT32" => unchecked((int)Combine(registers)),
            "UINT32" => Combine(registers),
            "FLOAT" => ConvertToFloat(registers),
            _ => registers[0]
        };

        if (value is bool)
        {
            return value;
        }

        var numeric = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        var scaled = (numeric * scaleFactor) + scaleOffset;

        return dataType switch
        {
            "INT32" => (int)scaled,
            "UINT32" => (uint)Math.Max(0, scaled),
            "FLOAT" => (float)scaled,
            "INT16" => (short)scaled,
            "UINT16" => (ushort)Math.Max(0, scaled),
            _ => scaled
        };
    }

    private static uint Combine(IReadOnlyList<ushort> registers)
    {
        if (registers.Count < 2)
        {
            throw new InvalidOperationException("Modbus 32 位数据需要至少两个寄存器。");
        }

        return ((uint)registers[0] << 16) | registers[1];
    }

    private static float ConvertToFloat(IReadOnlyList<ushort> registers)
    {
        var raw = Combine(registers);
        Span<byte> bytes = stackalloc byte[4];
        bytes[0] = (byte)(raw >> 24);
        bytes[1] = (byte)(raw >> 16);
        bytes[2] = (byte)(raw >> 8);
        bytes[3] = (byte)raw;

        if (BitConverter.IsLittleEndian)
        {
            bytes.Reverse();
        }

        return BitConverter.ToSingle(bytes);
    }

    private static string? TryGetString(IDictionary<string, object> source, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (source.TryGetValue(key, out var value) && value is not null)
            {
                return value switch
                {
                    string s => s,
                    System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString(),
                    _ => value.ToString()
                };
            }
        }
        return null;
    }

    private static int? TryGetInt(IDictionary<string, object> source, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (source.TryGetValue(key, out var value) && value is not null)
            {
                switch (value)
                {
                    case int i: return i;
                    case long l: return checked((int)l);
                    case double d: return checked((int)d);
                    case string s when int.TryParse(s, CultureInfo.InvariantCulture, out var parse): return parse;
                    case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetInt32(out var ji):
                        return ji;
                }
            }
        }
        return null;
    }

    private static double? TryGetDouble(IDictionary<string, object> source, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (source.TryGetValue(key, out var value) && value is not null)
            {
                switch (value)
                {
                    case double d: return d;
                    case float f: return f;
                    case int i: return i;
                    case long l: return l;
                    case string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parse): return parse;
                    case System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetDouble(out var jd):
                        return jd;
                }
            }
        }
        return null;
    }
}
