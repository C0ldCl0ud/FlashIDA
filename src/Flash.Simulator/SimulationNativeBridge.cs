using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Flash.IDA
{
    /// <summary>
    /// Only the native OpenMS C ABI needed for offline directory replay.
    /// No instrument callbacks, Thermo iAPI types or proprietary assemblies.
    /// Keep this signature in step with FLASHIdaWrapper and the C++ bridge.
    /// </summary>
    public sealed class SimulationNativeBridge : IDisposable
    {
        private const string NativeLibrary = "OpenMS.dll";

        [DllImport(NativeLibrary, CharSet = CharSet.Ansi)]
        private static extern IntPtr CreateFLASHIda(string configJson);

        [DllImport(NativeLibrary)]
        private static extern void DisposeFLASHIda(IntPtr instance);

        // Ninth argument is the original instrument scan number; never insert
        // it before the FAIMS voltage (see ADR-0035).
        [DllImport(NativeLibrary, CharSet = CharSet.Ansi)]
        private static extern int ProcessScan(IntPtr instance,
            double[] mzs, double[] intensities, int length,
            double rtMinutes, int msLevel, string description,
            double faimsCv, int instrumentScanNumber);

        [DllImport(NativeLibrary)]
        private static extern int GetNextScanCommand(IntPtr instance, ref ScanCommand command);

        private IntPtr instance;

        public SimulationNativeBridge(MethodParameters method)
        {
            if (method == null) throw new ArgumentNullException("method");
            Environment.SetEnvironmentVariable("OPENMS_DATA_PATH", ResolveDataPath(
                Environment.GetEnvironmentVariable("OPENMS_DATA_PATH"), AppDomain.CurrentDomain.BaseDirectory));
            instance = CreateFLASHIda(method.ToCppJson());
            if (instance == IntPtr.Zero)
                throw new InvalidOperationException("Native FLASHIda initialization failed; " +
                    "check the OpenMS.dll build and method configuration");
        }

        public static string ResolveDataPath(string configured, string baseDirectory)
        {
            string path = String.IsNullOrWhiteSpace(configured)
                ? Path.Combine(baseDirectory, "share", "OpenMS") : configured;
            path = Path.GetFullPath(path);
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException("OpenMS data directory not found: " + path);
            return path;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        private static extern bool FreeLibrary(IntPtr module);

        public static void CheckRuntime()
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string data = ResolveDataPath(Environment.GetEnvironmentVariable("OPENMS_DATA_PATH"), root);
            string dll = Path.Combine(root, NativeLibrary);
            // Load only the deployment's own library; never silently probe a different PATH build.
            if (!File.Exists(dll)) throw new FileNotFoundException("Missing native library", dll);
            IntPtr module = LoadLibraryEx(dll, IntPtr.Zero, 0x00001100);
            if (module == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot load " + dll);
            try
            {
                foreach (string name in new[] { "CreateFLASHIda", "DisposeFLASHIda", "ProcessScan", "GetNextScanCommand" })
                    if (GetProcAddress(module, name) == IntPtr.Zero)
                        throw new EntryPointNotFoundException(name);
                Console.WriteLine("Native library: " + dll);
                Console.WriteLine("OpenMS data: " + data);
                Console.WriteLine("Required exports present; ABI semantics and native replay remain unverified.");
            }
            finally { FreeLibrary(module); }
        }

        public int Process(SimulatedSpectrum scan, string description)
        {
            CheckNotDisposed();
            return ProcessScan(instance, scan.Mzs, scan.Intensities, scan.Mzs.Length,
                scan.RetentionTimeMinutes, scan.MsLevel, description ?? "",
                scan.FaimsCv, scan.InstrumentScanNumber);
        }

        public int AcknowledgeAgc(string description, double rtMinutes, double cv)
        {
            CheckNotDisposed();
            return ProcessScan(instance, new double[0], new double[0], 0,
                rtMinutes, 1, description ?? "", cv, 0);
        }

        public int NextCommand(ref ScanCommand command)
        {
            CheckNotDisposed();
            return GetNextScanCommand(instance, ref command);
        }

        private void CheckNotDisposed()
        {
            if (instance == IntPtr.Zero)
                throw new ObjectDisposedException("SimulationNativeBridge");
        }

        public void Dispose()
        {
            if (instance != IntPtr.Zero)
            {
                DisposeFLASHIda(instance);
                instance = IntPtr.Zero;
            }
            GC.SuppressFinalize(this);
        }

        ~SimulationNativeBridge()
        {
            if (instance != IntPtr.Zero)
                DisposeFLASHIda(instance);
        }
    }
}
