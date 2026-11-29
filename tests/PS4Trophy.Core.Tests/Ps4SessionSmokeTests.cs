using System.Text;
using PS4Trophy.Core.Ps4;
using PS4TrophyMount.Core.Native;
using PS4TrophyMount.Core.Services;
using Xunit;

namespace PS4Trophy.Core.Tests;

public class Ps4SessionSmokeTests
{
    [Fact]
    public async Task ConnectAsync_ToUnreachableLocalhost_FailsCleanlyWithMessageAndLogs()
    {
        using var mgr = new Ps4SessionManager();
        var logs = new List<string>();
        mgr.OnLog += logs.Add;

        var res = await mgr.ConnectAsync(new Ps4ConnectionConfig("127.0.0.1", 744, 2121, 9020, SendPayloadFirst: false));
        Assert.False(res.Success);
        Assert.False(string.IsNullOrWhiteSpace(res.Message));
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task SafeTrophyMounter_IgnoresNonStubClienthandlerMapAt0x4000_AndCallsInstallRpc()
    {
        var dbg = new FakePs4DbgClient
        {
            Maps =
            {
                // Simula entrada enganosa em 0x4000 (contém "clienthandler", mas não é "(NoName)clienthandler" nem stub válido)
                new MemoryMapEntry { Name = "clienthandler", Start = 0x4000, End = 0x8000, Prot = 3 },
                new MemoryMapEntry { Name = "(NoName)clienthandler", Start = 0x8000, End = 0xC000, Prot = 7, }
            },
            InstalledRpcStubAddress = 0x14000
        };
        // 0x8000 tem nome "(NoName)clienthandler" mas não contém assinatura RSTB/libkernel
        dbg.Memory[0x8000] = new byte[256];

        using var mounter = new SafeTrophyMounter(dbg);
        var logs = new List<string>();
        mounter.OnLog += logs.Add;

        var init = await mounter.InitializeAsync("192.168.1.103", 744);
        Assert.True(init.Success, init.Message);
        Assert.True(dbg.InstallRpcCalled);
        Assert.Contains(dbg.CalledStubs, s => s == 0x14000);
        Assert.DoesNotContain(dbg.CalledStubs, s => s == 0x4000);
        Assert.DoesNotContain(dbg.CalledStubs, s => s == 0x8000);
    }

    [Fact]
    public async Task SafeTrophyMounter_ReusedValidStubTimeout_FallsBackToFreshInstallRpc()
    {
        byte[] validStubHeader = new byte[256];
        Encoding.ASCII.GetBytes("RSTB").CopyTo(validStubHeader, 0);
        Encoding.ASCII.GetBytes("libkernel.sprx").CopyTo(validStubHeader, 0x4E);

        var dbg = new FakePs4DbgClient
        {
            Maps =
            {
                new MemoryMapEntry { Name = "(NoName)clienthandler", Start = 0x4000, End = 0x8000, Prot = 7 }
            },
            InstalledRpcStubAddress = 0x18000,
            TimeoutOnStub = 0x4000
        };
        dbg.Memory[0x4000] = validStubHeader;

        using var mounter = new SafeTrophyMounter(dbg);
        var res = await mounter.InitializeAsync("192.168.1.103", 744);

        Assert.True(res.Success, res.Message);
        Assert.True(dbg.InstallRpcCalled);
        Assert.Contains(0x4000UL, dbg.CalledStubs);
        Assert.Contains(0x18000UL, dbg.CalledStubs);
    }

    [Fact]
    public async Task SafeTrophyMounter_UsersFoldersMountUnmount_FollowsNativeMemoryLayout()
    {
        var dbg = new FakePs4DbgClient
        {
            InstalledRpcStubAddress = 0x14000,
            SimulateMounterCalls = true
        };
        using var mounter = new SafeTrophyMounter(dbg);

        var init = await mounter.InitializeAsync("192.168.1.103", 744);
        Assert.True(init.Success, init.Message);

        var usersRes = await mounter.GetUsersAsync();
        Assert.True(usersRes.Success, usersRes.Message);
        var user = Assert.Single(usersRes.Data!);
        Assert.Equal(0x10000001, user.Id);
        Assert.Equal("Ilicio", user.Name);

        var foldersRes = await mounter.GetTrophyFoldersAsync(user.Id);
        Assert.True(foldersRes.Success, foldersRes.Message);
        Assert.Equal(2, foldersRes.Data!.Count);
        Assert.DoesNotContain(foldersRes.Data!, f => f.Name.Equals("sce_trop", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("NPWR12514_00", foldersRes.Data[0].Name);
        Assert.Equal("NPWR15587_00", foldersRes.Data[1].Name);

        var mountRes = await mounter.MountTrophyAsync(user.Id, "NPWR12514_00");
        Assert.True(mountRes.Success, mountRes.Message);
        Assert.Equal(7, mountRes.Data);
        Assert.Equal("NPWR12514_00", dbg.LastMountedFolderName);

        var umountRes = await mounter.UnmountTrophyAsync(mountRes.Data, "NPWR12514_00");
        Assert.True(umountRes.Success, umountRes.Message);
        Assert.Equal("/mnt/pfs/../NPWR12514_00/", dbg.LastUnmountedPath);
    }

    [Fact]
    public async Task SafeTrophyMounter_PreservesMountedStateAcrossRefresh_IncludingHandleZero_AndUnmountsAll()
    {
        var dbg = new FakePs4DbgClient
        {
            InstalledRpcStubAddress = 0x14000,
            SimulateMounterCalls = true,
            NextMountHandles = new Queue<int>(new[] { 0, 5 })
        };
        using var mounter = new SafeTrophyMounter(dbg);
        await mounter.InitializeAsync("192.168.1.103", 744);

        var m1 = await mounter.MountTrophyAsync(0x10000001, "NPWR12514_00");
        var m2 = await mounter.MountTrophyAsync(0x10000001, "NPWR15587_00");
        Assert.True(m1.Success);
        Assert.Equal(0, m1.Data);
        Assert.True(m2.Success);
        Assert.Equal(5, m2.Data);

        // Recarrega a lista de pastas via f3 e confirma que IsMounted + MountHandle são preservados
        var refreshed = await mounter.GetTrophyFoldersAsync(0x10000001);
        Assert.True(refreshed.Success);
        Assert.All(refreshed.Data!, f => Assert.True(f.IsMounted));
        Assert.Equal(0, refreshed.Data![0].MountHandle);
        Assert.Equal(5, refreshed.Data![1].MountHandle);

        var umountAll = await mounter.UnmountAllAsync(refreshed.Data!);
        Assert.True(umountAll.Success, umountAll.Message);
        Assert.All(refreshed.Data!, f => Assert.False(f.IsMounted));
        Assert.Equal(2, dbg.UnmountedCalls.Count);
        Assert.Contains(dbg.UnmountedCalls, c => c.path == "/mnt/pfs/../NPWR12514_00/" && c.handle == 0);
        Assert.Contains(dbg.UnmountedCalls, c => c.path == "/mnt/pfs/../NPWR15587_00/" && c.handle == 5);
    }

    private sealed class FakePs4DbgClient : IPS4DbgClient
    {
        private ulong _nextAlloc = 0x10000;
        private ulong _customAddr;
        public List<MemoryMapEntry> Maps { get; } = new();
        public Dictionary<ulong, byte[]> Memory { get; } = new();
        public List<ulong> CalledStubs { get; } = new();
        public ulong InstalledRpcStubAddress { get; set; } = 0x14000;
        public ulong? TimeoutOnStub { get; set; }
        public bool InstallRpcCalled { get; private set; }
        public bool SimulateMounterCalls { get; set; }
        public string? LastMountedFolderName { get; private set; }
        public string? LastUnmountedPath { get; private set; }
        public Queue<int> NextMountHandles { get; set; } = new();
        public List<(int handle, string path)> UnmountedCalls { get; } = new();

        public bool IsConnected { get; private set; }
        public string? ConnectedIp { get; private set; }
        public event Action<string>? OnLog;

        public Task<bool> ConnectAsync(string ip, int port = 744, int timeoutMs = 5000)
        {
            IsConnected = true;
            ConnectedIp = ip;
            OnLog?.Invoke($"[FakeDBG] Connected to {ip}:{port}");
            return Task.FromResult(true);
        }

        public void Disconnect() => IsConnected = false;

        public Task<bool> SendPayloadAsync(string ip, int port = 9020, int timeoutMs = 5000) => Task.FromResult(true);

        public Task<IReadOnlyList<ProcessEntry>> GetProcessListAsync()
            => Task.FromResult<IReadOnlyList<ProcessEntry>>(new[] { new ProcessEntry { Name = "SceShellCore", Pid = 41 } });

        public Task<IReadOnlyList<MemoryMapEntry>> GetProcessMapsAsync(int pid)
            => Task.FromResult<IReadOnlyList<MemoryMapEntry>>(Maps);

        public Task<ulong> InstallRpcAsync(int pid)
        {
            InstallRpcCalled = true;
            return Task.FromResult(InstalledRpcStubAddress);
        }

        public Task<ulong> AllocateMemoryAsync(int pid, int size)
        {
            ulong addr = _nextAlloc;
            _nextAlloc += 0x4000;
            Memory[addr] = new byte[size];
            return Task.FromResult(addr);
        }

        public Task FreeMemoryAsync(int pid, ulong address, int size)
        {
            Memory.Remove(address);
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadMemoryAsync(int pid, ulong address, int length)
        {
            if (Memory.TryGetValue(address, out var data))
                return Task.FromResult(data.Take(length).ToArray());
            return Task.FromResult(new byte[length]);
        }

        public Task WriteMemoryAsync(int pid, ulong address, byte[] data)
        {
            if (_customAddr == 0 && data.Length == 1598)
                _customAddr = address;
            Memory[address] = data.ToArray();
            return Task.CompletedTask;
        }

        public Task<ulong> CallAsync(int pid, ulong rpcStub, ulong address, params object[] args)
        {
            CalledStubs.Add(rpcStub);
            if (TimeoutOnStub == rpcStub)
            {
                IsConnected = false;
                throw new TimeoutException("Simulated RPC stall");
            }

            if (SimulateMounterCalls && _customAddr != 0)
            {
                ulong offset = address - _customAddr;
                if (offset == 0x1B0 && args.Length == 2) // f2 GetUsers
                {
                    ulong mem = (ulong)args[0];
                    var buf = new byte[192];
                    BitConverter.GetBytes(0x10000001).CopyTo(buf, 0);
                    BitConverter.GetBytes(-1).CopyTo(buf, 4);
                    BitConverter.GetBytes(-1).CopyTo(buf, 8);
                    BitConverter.GetBytes(-1).CopyTo(buf, 12);
                    Encoding.ASCII.GetBytes("Ilicio").CopyTo(buf, 80);
                    Memory[mem] = buf;
                    return Task.FromResult(0UL);
                }
                if (offset == 0x200 && args.Length == 2) // f3 GetDirs
                {
                    ulong bufAddr = Convert.ToUInt64(args[1]);
                    if (bufAddr == 0) return Task.FromResult(5UL);
                    var dirBytes = new byte[80];
                    Encoding.ASCII.GetBytes(".").CopyTo(dirBytes, 0);
                    Encoding.ASCII.GetBytes("..").CopyTo(dirBytes, 16);
                    Encoding.ASCII.GetBytes("sce_trop").CopyTo(dirBytes, 32);
                    Encoding.ASCII.GetBytes("NPWR12514_00").CopyTo(dirBytes, 48);
                    Encoding.ASCII.GetBytes("NPWR15587_00").CopyTo(dirBytes, 64);
                    Memory[bufAddr] = dirBytes;
                    return Task.FromResult(5UL);
                }
                if (offset == 0x290 && args.Length == 2) // f4 Mount
                {
                    ulong nameAddr = (ulong)args[1];
                    LastMountedFolderName = Encoding.ASCII.GetString(Memory[nameAddr]).TrimEnd('\0');
                    int handle = NextMountHandles.Count > 0 ? NextMountHandles.Dequeue() : 7;
                    return Task.FromResult(unchecked((ulong)(long)handle));
                }
                if (offset == 0x330 && args.Length == 2) // f5 Unmount
                {
                    int handle = Convert.ToInt32(args[0]);
                    ulong pathAddr = (ulong)args[1];
                    LastUnmountedPath = Encoding.ASCII.GetString(Memory[pathAddr]).TrimEnd('\0');
                    UnmountedCalls.Add((handle, LastUnmountedPath));
                    return Task.FromResult(0UL);
                }
            }

            return Task.FromResult(3UL);
        }

        public Task NotifyAsync(string message) => Task.CompletedTask;
        public void Dispose() { }
    }
}
