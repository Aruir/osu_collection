using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class Injector
{
    private const uint PROCESS_CREATE_THREAD = 0x0002;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, uint size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr h, IntPtr attr, uint stack, IntPtr start, IntPtr param, uint flags, out uint tid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr h, out uint code);

    private static byte[] Read(IntPtr h, IntPtr addr, int size)
    {
        byte[] b = new byte[size];
        IntPtr read;
        if (!ReadProcessMemory(h, addr, b, (IntPtr)size, out read))
            throw new Exception("ReadProcessMemory failed at 0x" + addr.ToInt64().ToString("X") + " err=" + Marshal.GetLastWin32Error());
        return b;
    }
    private static int ReadInt(IntPtr h, IntPtr addr) { return BitConverter.ToInt32(Read(h, addr, 4), 0); }
    private static uint ReadUInt(IntPtr h, IntPtr addr) { return BitConverter.ToUInt32(Read(h, addr, 4), 0); }
    private static ushort ReadUShort(IntPtr h, IntPtr addr) { return BitConverter.ToUInt16(Read(h, addr, 2), 0); }

    private static IntPtr FindModule(Process p, string name)
    {
        foreach (ProcessModule m in p.Modules)
        {
            if (string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase))
                return m.BaseAddress;
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindExport(IntPtr h, IntPtr moduleBase, string name)
    {
        int pe = ReadInt(h, IntPtr.Add(moduleBase, 0x3C));
        IntPtr peAddr = IntPtr.Add(moduleBase, pe);
        uint exportRva = ReadUInt(h, IntPtr.Add(peAddr, 0x78));
        IntPtr exp = IntPtr.Add(moduleBase, (int)exportRva);
        uint numFuncs = ReadUInt(h, IntPtr.Add(exp, 0x14));
        uint numNames = ReadUInt(h, IntPtr.Add(exp, 0x18));
        uint addrFuncs = ReadUInt(h, IntPtr.Add(exp, 0x1C));
        uint addrNames = ReadUInt(h, IntPtr.Add(exp, 0x20));
        uint addrOrds = ReadUInt(h, IntPtr.Add(exp, 0x24));
        for (uint i = 0; i < numNames; i++)
        {
            uint nameRva = ReadUInt(h, IntPtr.Add(moduleBase, (int)addrNames + (int)(i * 4)));
            string s = ReadCString(h, IntPtr.Add(moduleBase, (int)nameRva));
            if (s == name)
            {
                ushort ord = ReadUShort(h, IntPtr.Add(moduleBase, (int)addrOrds + (int)(i * 2)));
                uint fnRva = ReadUInt(h, IntPtr.Add(moduleBase, (int)addrFuncs + (int)ord * 4));
                return IntPtr.Add(moduleBase, (int)fnRva);
            }
        }
        return IntPtr.Zero;
    }

    private static string ReadCString(IntPtr h, IntPtr addr)
    {
        StringBuilder sb = new StringBuilder();
        while (true)
        {
            byte[] b = Read(h, addr, 1);
            if (b[0] == 0) break;
            sb.Append((char)b[0]);
            addr = IntPtr.Add(addr, 1);
        }
        return sb.ToString();
    }

    private static byte[] U16(string s)
    {
        return Encoding.Unicode.GetBytes(s + "\0");
    }

    private static void Push(byte[] code, int value)
    {
        List<byte> l = new List<byte>(code);
        l.Add(0x68);
        l.AddRange(BitConverter.GetBytes(value));
        code = l.ToArray();
    }
    private static void Append(ref byte[] code, params byte[] more)
    {
        byte[] n = new byte[code.Length + more.Length];
        Buffer.BlockCopy(code, 0, n, 0, code.Length);
        Buffer.BlockCopy(more, 0, n, code.Length, more.Length);
        code = n;
    }
    private static void PushImm(ref byte[] code, int value)
    {
        byte[] b = new byte[5];
        b[0] = 0x68;
        Array.Copy(BitConverter.GetBytes(value), 0, b, 1, 4);
        Append(ref code, b);
    }
    private static void PushReg(ref byte[] code, byte reg) { Append(ref code, 0x50); } // 0x50 eax, 0x52 edx

    private static IntPtr Alloc(IntPtr h, int size, bool exec)
    {
        uint prot = exec ? 0x40u : 0x04u;
        IntPtr p = VirtualAllocEx(h, IntPtr.Zero, (uint)Math.Max(size, 1), 0x3000u, prot);
        if (p == IntPtr.Zero) throw new Exception("VirtualAllocEx failed err=" + Marshal.GetLastWin32Error());
        return p;
    }
    private static IntPtr AllocWrite(IntPtr h, byte[] data, bool exec)
    {
        IntPtr p = Alloc(h, data.Length, exec);
        IntPtr written;
        if (!WriteProcessMemory(h, p, data, (IntPtr)data.Length, out written))
            throw new Exception("WriteProcessMemory failed err=" + Marshal.GetLastWin32Error());
        return p;
    }
    private static IntPtr AllocString(IntPtr h, string s)
    {
        if (s == null) return IntPtr.Zero;
        return AllocWrite(h, U16(s), false);
    }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length < 4)
            {
                Console.WriteLine("usage: inject.exe <pid> <dllPath> <typeFullName> <methodName> [argument]");
                return 1;
            }
            int pid = int.Parse(args[0]);
            string dllPath = Path.GetFullPath(args[1]);
            string typeName = args[2];
            string methodName = args[3];
            string argument = args.Length > 4 ? args[4] : null;

            Process p = Process.GetProcessById(pid);
            IntPtr mod = FindModule(p, "mscoree.dll");
            if (mod == IntPtr.Zero) { Console.WriteLine("mscoree.dll not found in target"); return 2; }
            Console.WriteLine("mscoree base=0x" + mod.ToInt64().ToString("X8"));

            IntPtr h = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, false, pid);
            if (h == IntPtr.Zero) { Console.WriteLine("OpenProcess failed err=" + Marshal.GetLastWin32Error()); return 3; }

            IntPtr bind = FindExport(h, mod, "CorBindToRuntimeEx");
            Console.WriteLine("CorBindToRuntimeEx=0x" + bind.ToInt64().ToString("X8"));
            if (bind == IntPtr.Zero) return 4;

            Guid clsid = new Guid(0x90F1A06E, 0x7712, 0x4762, 0x86, 0xB5, 0x7A, 0x5E, 0xBA, 0x6B, 0xDB, 0x02);
            Guid iid = new Guid(0x90F1A06C, 0x7712, 0x4762, 0x86, 0xB5, 0x7A, 0x5E, 0xBA, 0x6B, 0xDB, 0x02);

            IntPtr ppv = Alloc(h, 4, false);
            IntPtr riid = AllocWrite(h, iid.ToByteArray(), false);
            IntPtr rclsid = AllocWrite(h, clsid.ToByteArray(), false);
            IntPtr wBuildFlavor = AllocString(h, "wks");
            IntPtr wVersion = AllocString(h, "v4.0.30319");
            IntPtr pRet = Alloc(h, 4, false);
            IntPtr pArg = AllocString(h, argument);
            IntPtr wMethod = AllocString(h, methodName);
            IntPtr wType = AllocString(h, typeName);
            IntPtr wAssembly = AllocString(h, dllPath);

            byte[] code = new byte[0];
            // CorBindToRuntimeEx(version, buildFlavor, 0, clsid, iid, &ppv)
            PushImm(ref code, ppv.ToInt32());
            PushImm(ref code, riid.ToInt32());
            PushImm(ref code, rclsid.ToInt32());
            Append(ref code, 0x6A, 0x00);
            PushImm(ref code, wBuildFlavor.ToInt32());
            PushImm(ref code, wVersion.ToInt32());
            Append(ref code, 0xB8); Append(ref code, BitConverter.GetBytes(bind.ToInt32())); // mov eax, bind
            Append(ref code, 0xFF, 0xD0); // call eax

            // Start()
            Append(ref code, 0x8B, 0x15); Append(ref code, BitConverter.GetBytes(ppv.ToInt32())); // mov edx,[ppv]
            Append(ref code, 0x8B, 0x02); // mov eax,[edx]
            Append(ref code, 0x8B, 0x40, 0x0C); // mov eax,[eax+0xC]
            Append(ref code, 0x52); // push edx
            Append(ref code, 0xFF, 0xD0); // call eax

            // ExecuteInDefaultAppDomain(assembly, type, method, arg, &ret)
            Append(ref code, 0x8B, 0x15); Append(ref code, BitConverter.GetBytes(ppv.ToInt32()));
            Append(ref code, 0x8B, 0x02);
            Append(ref code, 0x8B, 0x40, 0x2C); // mov eax,[eax+0x2C]
            PushImm(ref code, pRet.ToInt32());
            if (pArg != IntPtr.Zero) PushImm(ref code, pArg.ToInt32()); else Append(ref code, 0x6A, 0x00);
            PushImm(ref code, wMethod.ToInt32());
            PushImm(ref code, wType.ToInt32());
            PushImm(ref code, wAssembly.ToInt32());
            Append(ref code, 0x52); // push edx (this)
            Append(ref code, 0xFF, 0xD0);
            Append(ref code, 0xC3);

            IntPtr codePtr = AllocWrite(h, code, true);
            Console.WriteLine("stub at 0x" + codePtr.ToInt64().ToString("X8") + " len=" + code.Length);
            uint tid;
            IntPtr th = CreateRemoteThread(h, IntPtr.Zero, 0, codePtr, IntPtr.Zero, 0, out tid);
            if (th == IntPtr.Zero) { Console.WriteLine("CreateRemoteThread failed err=" + Marshal.GetLastWin32Error()); return 5; }
            uint wait = WaitForSingleObject(th, 30000);
            uint exitCode = 0;
            GetExitCodeThread(th, out exitCode);
            int retVal = BitConverter.ToInt32(Read(h, pRet, 4), 0);
            Console.WriteLine("thread wait=" + wait + " exitCode=" + exitCode + " ExecuteInDefaultAppDomain ret=0x" + retVal.ToString("X8"));
            CloseHandle(th);
            CloseHandle(h);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR: " + ex);
            return 99;
        }
    }
}
