using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using UAssetAPI;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;

namespace UAssetGUI
{
    public static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        private const int STD_OUTPUT_HANDLE = -11;
        private const uint FILE_TYPE_UNKNOWN = 0x0000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr hFile);

        internal static bool IsOutputRedirected() // false = GUI, true = file/pipe/console
        {
            if (!Console.IsOutputRedirected) return false;

            IntPtr stdOutHandle = GetStdHandle(STD_OUTPUT_HANDLE);
            if (stdOutHandle == IntPtr.Zero || stdOutHandle == new IntPtr(-1)) return false;

            uint fileType = GetFileType(stdOutHandle);
            return fileType != FILE_TYPE_UNKNOWN;
        }

        internal static void AttachConsoleToParent()
        {
            if (!IsOutputRedirected()) AttachConsole(-1);
        }

        internal static string ExtractCompressedResource(string resourceName, string outPath, Assembly targetAsm = null)
        {
            using (var stream = (targetAsm ?? typeof(Program).Assembly).GetManifestResourceStream(resourceName))
            {
                if (stream == null) return null;

                // compare hash of new compressed data to hash of compressed data already on disk (saved as .sha256 file)
                // this avoids unnecessary disk writes and improves load time
                byte[] newStreamHash = Array.Empty<byte>();
                using (SHA256 hash = SHA256.Create())
                {
                    newStreamHash = hash.ComputeHash(stream);
                    stream.Seek(0, SeekOrigin.Begin);
                }

                byte[] currentStreamHash = Array.Empty<byte>();
                string streamHashPath = Path.ChangeExtension(outPath, Path.GetExtension(outPath) + ".sha256");
                try
                {
                    if (File.Exists(streamHashPath)) currentStreamHash = File.ReadAllBytes(streamHashPath);
                }
                catch
                {
                    currentStreamHash = Array.Empty<byte>();
                }

                if (currentStreamHash.Length > 0 && newStreamHash.Length > 0 && currentStreamHash.SequenceEqual(newStreamHash) && File.Exists(outPath))
                {
                    // hashes are equal, OK to skip decompress/write routine
                    return outPath;
                }

                try
                {
                    using (FileStream newFileStream = File.Open(outPath, FileMode.Create, FileAccess.Write))
                    {
                        using (var gzipStream = new GZipStream(stream, CompressionMode.Decompress))
                        {
                            gzipStream.CopyTo(newFileStream);
                        }
                    }

                    // write new hash
                    File.WriteAllBytes(streamHashPath, newStreamHash);

                    return outPath;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DirectoryNotFoundException || ex is FileNotFoundException)
                {
                    // OK as long as the file exists, probably another instance of the software is already open
                    return File.Exists(outPath) ? outPath : null;
                }
            }
        }

        private static List<Type> strongRefs = new List<Type>();
        public static List<string> args;
        internal static bool DidResetEverythingThisStartup = false;
        internal static string DidResetEverythingThisStartupErrorMessage = null;
        internal static string OverrideLangCode = null;

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        public static void Main()
        {
            try
            {
                if (Environment.OSVersion.Version.Major >= 6) SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetDefaultFont(new Font(new FontFamily("Microsoft Sans Serif"), 8.25f)); // default font changed in .NET Core 3.0

                args = Environment.GetCommandLineArgs().ToList();

                UAGConfig.IsPortable = false;

                for (int i = 0; i < args.Count; i++)
                {
                    switch (args[i])
                    {
                        case "portable":
                        case "--portable":
                            UAGConfig.IsPortable = true;

                            args.RemoveAt(i);
                            i--;
                            break;
                        case "--force_reset_absolutely_everything_permanently":
                            DidResetEverythingThisStartup = true;
                            DidResetEverythingThisStartupErrorMessage = null; // to re-evaluate after SafeToAccessConfigFolder

                            args.RemoveAt(i);
                            i--;
                            break;
                        case "--lang":
                            OverrideLangCode = args[i + 1];

                            args.RemoveAt(i);
                            args.RemoveAt(i);
                            i--;
                            break;
                    }
                }

                // if a file at Data\config.json exists and has the word "UAssetGUI" in it, start up in portable mode
                try
                {
                    string desiredConfigFile = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "Data", "config.json");
                    if (File.Exists(desiredConfigFile) && File.ReadAllText(desiredConfigFile).Contains("UAssetGUI"))
                    {
                        UAGConfig.IsPortable = true;
                    }
                }
                catch
                {

                }

                // only from here is it safe to reference ConfigFolder
                UAGConfig.SafeToAccessConfigFolder = true;

                // now attempt to reset everything if so instructed
                if (DidResetEverythingThisStartup)
                {
                    Thread.Sleep(1000); // ensure that other instances of the software can close first
                    try
                    {
                        UAGUtils.DeleteDirectoryQuick(UAGConfig.ConfigFolder, true);
                        UAGUtils.DeleteDirectoryQuick(UAGConfig.TempFolder, true);
                    }
                    catch (Exception ex)
                    {
                        DidResetEverythingThisStartupErrorMessage = ex.Message + "\n" + ex.StackTrace;
                    }
                }

                if (args.Count >= 2)
                {
                    Usmap selectedMappings = null;

                    switch (args[1].ToLowerInvariant())
                    {
                        // tojson <source> <destination> <engine version> [mappings name or path]
                        // UAssetGUI tojson A.umap B.json 4.23 C:\Outriders.usmap
                        case "tojson":
                            AttachConsoleToParent();

                            try
                            {
                                if (args.Count < 5)
                                {
                                    Console.WriteLine("Usage: UAssetGUI tojson <source> <destination> <engine version> [mappings name or path]");
                                    return;
                                }
                                if (args.Count >= 6)
                                {
                                    string mappingsTarget = args[5];

                                    UAGConfig.LoadMappings();
                                    bool loadedMappings = UAGConfig.TryGetMappings(args[5], out selectedMappings);

                                    if (!loadedMappings)
                                    {
                                        try
                                        {
                                            selectedMappings = new Usmap(mappingsTarget);
                                        }
                                        catch { }
                                    }
                                }

                                EngineVersion selectedVer = EngineVersion.UNKNOWN;
                                if (int.TryParse(args[4], out int selectedVerRaw))
                                {
                                    selectedVer = EngineVersion.VER_UE4_0 + selectedVerRaw;
                                }
                                else if (args[4].Contains('.'))
                                {
                                    Enum.TryParse("VER_UE" + args[4].Replace('.', '_'), out selectedVer);
                                }
                                else
                                {
                                    Enum.TryParse(args[4], out selectedVer);
                                }

                                string jsonSerializedAsset = new UAsset(args[2], selectedVer, selectedMappings).SerializeJson(Newtonsoft.Json.Formatting.Indented);
                                File.WriteAllText(args[3], jsonSerializedAsset);
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine(ex);
                            }
                            return;
                        // fromjson <source> <destination> [mappings name or path]
                        // UAssetGUI fromjson B.json A.umap Outriders
                        case "fromjson":
                            AttachConsoleToParent();

                            try
                            {
                                UAGConfig.LoadMappings();

                                if (args.Count < 4)
                                {
                                    Console.WriteLine("Usage: UAssetGUI fromjson <source> <destination> [mappings name or path]");
                                    return;
                                }
                                if (args.Count >= 5)
                                {
                                    string mappingsTarget = args[4];

                                    UAGConfig.LoadMappings();
                                    bool loadedMappings = UAGConfig.TryGetMappings(args[4], out selectedMappings);

                                    if (!loadedMappings)
                                    {
                                        try
                                        {
                                            selectedMappings = new Usmap(mappingsTarget);
                                        }
                                        catch { }
                                    }
                                }

                                UAsset jsonDeserializedAsset = null;
                                using (var sr = new FileStream(args[2], FileMode.Open))
                                {
                                    jsonDeserializedAsset = UAsset.DeserializeJson(sr);
                                }

                                if (jsonDeserializedAsset != null)
                                {
                                    jsonDeserializedAsset.Mappings = selectedMappings;
                                    jsonDeserializedAsset.FilePath = args[2];
                                    jsonDeserializedAsset.Write(args[3]);
                                }
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine(ex);
                            }

                            return;
                        case "version":
                            AttachConsoleToParent();
                            UAGUtils.InitDisplayVersion();
                            Console.WriteLine(UAGUtils.DisplayVersion);
                            return;
                    }
                }

                // set up assembly extracting (needs config folder to be set up)
                if (!DidResetEverythingThisStartup)
                {
                    try
                    {
                        // extract .dll.gz resources and load them on demand
                        AssemblyLoadContext.Default.Resolving += (context, assemblyName) =>
                        {
                            string libsPath = Path.Combine(UAGConfig.ConfigFolder, "Libraries");
                            Directory.CreateDirectory(UAGConfig.ConfigFolder);
                            Directory.CreateDirectory(libsPath);

                            string outPath = ExtractCompressedResource("UAssetGUI." + assemblyName.Name + ".dll.gz", Path.Combine(libsPath, assemblyName.Name + ".dll"));
                            if (outPath == null) return null; // if not found, fall back to default behavior
                            return Assembly.LoadFrom(outPath);
                        };

                        strongRefs.Add(typeof(System.Collections.Immutable.ImmutableArray));
                        strongRefs.Add(typeof(System.Reflection.Metadata.MetadataReader));
                    }
                    catch (Exception ex)
                    {
                        try { UAGConfig.LogToDisk(ex.ToString(), LogLevel.Error); } catch { }
                        Clipboard.SetText(ex.ToString());
                    }
                }

                Form1 f1 = new Form1
                {
                    Size = new System.Drawing.Size(1000, 700)
                };
                Application.Run(f1);
            }
            catch (Exception ex)
            {
                try { UAGConfig.LogToDisk(ex.ToString(), LogLevel.Error); } catch { }
                Clipboard.SetText(ex.ToString());
            }
        }
    }
}
