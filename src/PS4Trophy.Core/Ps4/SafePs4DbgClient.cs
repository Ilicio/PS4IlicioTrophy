using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PS4TrophyMount.Core.Native;
using PS4TrophyMount.Core.Services;

namespace PS4Trophy.Core.Ps4;

/// <summary>
/// Cliente PS4DBG baseado exatamente no libdebug.PS4DBG (aMounterOfTrophies.exe),
/// porém com timeouts finitos no socket TCP, fechamento limpo do socket em erros
/// e diagnóstico claro para evitar travamentos infinitos na UI.
/// </summary>
public sealed class SafePs4DbgClient : IPS4DbgClient, IDisposable
{
    private const int DefaultSocketSendTimeoutMs = 10_000;
    private const int DefaultSocketReceiveTimeoutMs = 15_000;
    private const int RpcInitReceiveTimeoutMs = 8_000;

    private static readonly FieldInfo? SockField =
        typeof(libdebug.PS4DBG).GetField("sock", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static readonly FieldInfo? EnpField =
        typeof(libdebug.PS4DBG).GetField("enp", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private libdebug.PS4DBG? _dbg;
    private readonly object _lock = new();

    public bool IsConnected => _dbg?.IsConnected ?? false;
    public string? ConnectedIp { get; private set; }

    public event Action<string>? OnLog;
    private void Log(string message) => OnLog?.Invoke(message);

    public Task<bool> ConnectAsync(string ip, int port = PS4DbgConstants.DefaultPort, int timeoutMs = 5000)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                try
                {
                    DisconnectUnsafe();
                    Log($"[PS4DBG] Inicializando libdebug nativo e conectando a {ip}:{port}...");

                    _dbg = new libdebug.PS4DBG(ip);
                    if (port != PS4DbgConstants.DefaultPort && IPAddress.TryParse(ip, out var addr))
                    {
                        EnpField?.SetValue(_dbg, new IPEndPoint(addr, port));
                    }

                    _dbg.Connect();

                    if (!_dbg.IsConnected)
                    {
                        Log($"[PS4DBG] Falha ao conectar em {ip}:{port}. Verifique se o payload ps4debug está ativo.");
                        DisconnectUnsafe();
                        return false;
                    }

                    ConfigureSocketTimeouts(DefaultSocketSendTimeoutMs, DefaultSocketReceiveTimeoutMs);
                    ConnectedIp = ip;
                    Log($"[PS4DBG] Conectado com sucesso a {ip}:{port} (SendTimeout=10s, RecvTimeout=15s).");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"[PS4DBG] Erro ao conectar em {ip}:{port}: {ex.Message}");
                    DisconnectUnsafe();
                    return false;
                }
            }
        });
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            DisconnectUnsafe();
        }
    }

    public async Task<bool> SendPayloadAsync(string ip, int port = PS4DbgConstants.DefaultBinLoaderPort, int timeoutMs = 5000)
    {
        try
        {
            Log("[BinLoader] Carregando payload ps4debug embutido...");
            var asm = typeof(PS4DbgClient).Assembly;
            await using var stream = asm.GetManifestResourceStream("PS4TrophyMount.Core.Resources.ps4debug.bin");
            if (stream == null)
                throw new InvalidOperationException("Recurso PS4TrophyMount.Core.Resources.ps4debug.bin não encontrado.");

            var buffer = new byte[stream.Length];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total));
                if (n == 0) break;
                total += n;
            }

            Log($"[BinLoader] Conectando ao BinLoader em {ip}:{port}...");
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = timeoutMs,
                ReceiveTimeout = timeoutMs
            };

            using var cts = new CancellationTokenSource(timeoutMs);
            await socket.ConnectAsync(ip, port, cts.Token);

            Log($"[BinLoader] Enviando {total} bytes de ps4debug.bin...");
            int sent = 0;
            while (sent < total)
            {
                sent += await socket.SendAsync(buffer.AsMemory(sent, total - sent), SocketFlags.None, cts.Token);
            }

            Log("[BinLoader] Payload ps4debug enviado com sucesso! Aguardando inicialização...");
            await Task.Delay(1500);
            return true;
        }
        catch (Exception ex)
        {
            Log($"[BinLoader] Erro ao enviar payload: {ex.Message}");
            return false;
        }
    }

    public Task<IReadOnlyList<ProcessEntry>> GetProcessListAsync()
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                Log("[PS4DBG] Solicitando lista de processos ao console...");
                var plist = _dbg!.GetProcessList();

                var list = new List<ProcessEntry>();
                if (plist?.processes != null)
                {
                    foreach (var p in plist.processes)
                    {
                        if (p != null)
                        {
                            list.Add(new ProcessEntry
                            {
                                Name = TrimNulls(p.name),
                                Pid = p.pid
                            });
                        }
                    }
                }

                Log($"[PS4DBG] Processos carregados com sucesso! ({list.Count} encontrados)");
                return (IReadOnlyList<ProcessEntry>)list;
            }
        });
    }

    public Task<IReadOnlyList<MemoryMapEntry>> GetProcessMapsAsync(int pid)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                var pmap = _dbg!.GetProcessMaps(pid);
                var list = new List<MemoryMapEntry>();
                if (pmap?.entries != null)
                {
                    foreach (var m in pmap.entries)
                    {
                        if (m != null)
                        {
                            list.Add(new MemoryMapEntry
                            {
                                Name = TrimNulls(m.name),
                                Start = m.start,
                                End = m.end,
                                Offset = m.offset,
                                Prot = (ushort)m.prot
                            });
                        }
                    }
                }
                return (IReadOnlyList<MemoryMapEntry>)list;
            }
        });
    }

    public Task<ulong> InstallRpcAsync(int pid)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                return _dbg!.InstallRPC(pid);
            }
        });
    }

    public Task<ulong> AllocateMemoryAsync(int pid, int size)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                return _dbg!.AllocateMemory(pid, size);
            }
        });
    }

    public Task FreeMemoryAsync(int pid, ulong address, int size)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                _dbg!.FreeMemory(pid, address, size);
            }
        });
    }

    public Task<byte[]> ReadMemoryAsync(int pid, ulong address, int length)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                return _dbg!.ReadMemory(pid, address, length);
            }
        });
    }

    public Task WriteMemoryAsync(int pid, ulong address, byte[] data)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                _dbg!.WriteMemory(pid, address, data);
            }
        });
    }

    public Task<ulong> CallAsync(int pid, ulong rpcStub, ulong address, params object[] args)
    {
        return CallWithTimeoutAsync(pid, rpcStub, address, RpcInitReceiveTimeoutMs, args);
    }

    public Task<ulong> CallWithTimeoutAsync(int pid, ulong rpcStub, ulong address, int receiveTimeoutMs, params object[] args)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                ConfigureSocketTimeouts(DefaultSocketSendTimeoutMs, receiveTimeoutMs);
                try
                {
                    return _dbg!.Call(pid, rpcStub, address, args ?? Array.Empty<object>());
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    Log($"[PS4DBG] Timeout ({receiveTimeoutMs} ms) aguardando resposta RPC em stub=0x{rpcStub:X}, addr=0x{address:X}.");
                    DisconnectUnsafe();
                    throw new TimeoutException(
                        $"Timeout ({receiveTimeoutMs} ms) aguardando retorno RPC do PS4 (stub=0x{rpcStub:X}, addr=0x{address:X}).",
                        ex);
                }
                finally
                {
                    if (_dbg?.IsConnected == true)
                        ConfigureSocketTimeouts(DefaultSocketSendTimeoutMs, DefaultSocketReceiveTimeoutMs);
                }
            }
        });
    }

    public Task NotifyAsync(string message)
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                CheckConnected();
                _dbg!.Notify(222, message);
            }
        });
    }

    private void CheckConnected()
    {
        if (!IsConnected || _dbg == null)
            throw new InvalidOperationException("Não conectado ao PS4 (PS4DBG).");
    }

    private void ConfigureSocketTimeouts(int sendTimeoutMs, int receiveTimeoutMs)
    {
        if (_dbg == null) return;
        if (SockField?.GetValue(_dbg) is Socket sock)
        {
            sock.SendTimeout = sendTimeoutMs;
            sock.ReceiveTimeout = receiveTimeoutMs;
        }
    }

    private void DisconnectUnsafe()
    {
        if (_dbg != null)
        {
            var sock = SockField?.GetValue(_dbg) as Socket;
            try
            {
                if (sock != null && sock.Connected)
                    sock.SendTimeout = 1500;
                if (_dbg.IsConnected)
                    _dbg.Disconnect();
            }
            catch { }
            finally
            {
                if (sock != null)
                {
                    try { sock.Shutdown(SocketShutdown.Both); } catch { }
                    try { sock.Dispose(); } catch { }
                }
            }

            _dbg = null;
        }

        ConnectedIp = null;
    }

    private static string TrimNulls(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        int idx = value.IndexOf('\0');
        return idx >= 0 ? value[..idx] : value;
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }
}
