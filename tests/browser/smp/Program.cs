using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

class Program
{
    [DllImport("smp_probe", EntryPoint = "SmpProbe")]
    private static extern int RunProbe();

    static int Main()
    {
        int result = RunProbe();
        Console.WriteLine($"SMP probe returned {result}");
        return result;
    }
}
