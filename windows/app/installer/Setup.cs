using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XenaTV.Windows.Setup
{
    internal static class Program
    {
        private const string ResourceName = "XenaTVPortable.zip";

        [STAThread]
        private static int Main(string[] args)
        {
            bool selfTest = args != null && args.Length >= 2 && args[0] == "--self-test-install";
            string target = selfTest
                ? args[1]
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "XenaTV");

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (selfTest)
            {
                try
                {
                    Install(target);
                    string testPrograms = Path.Combine(target, "_selftest-start-menu");
                    CreateStartMenuShortcut(target, testPrograms);
                    return File.Exists(Path.Combine(testPrograms, "XenaTV Windows.lnk")) ? 0 : 1;
                }
                catch { return 1; }
            }
            if (!selfTest && MessageBox.Show(
                "Instalar XenaTV Windows 0.1 para o usuário atual?\n\nDestino: " + target + "\n\nA instalação não requer privilégios de administrador.",
                "Instalador XenaTV", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 0;

            try
            {
                Install(target);
                string shortcutWarning = "";
                try { CreateStartMenuShortcut(target, null); }
                catch { shortcutWarning = "\n\nO aplicativo foi instalado, mas o atalho do Menu Iniciar não pôde ser criado."; }

                MessageBox.Show("XenaTV Windows foi instalado em:\n" + target + shortcutWarning,
                    "Instalação concluída", MessageBoxButtons.OK, MessageBoxIcon.Information);
                string executable = Path.Combine(target, "XenaTV.Windows.exe");
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                        FileName = executable, WorkingDirectory = target, UseShellExecute = true
                    });
                }
                catch
                {
                    MessageBox.Show("O aplicativo foi instalado, mas não conseguiu abrir automaticamente. Use o atalho do Menu Iniciar.",
                        "XenaTV instalado", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("A instalação não foi concluída. Tipo do erro: " + ex.GetType().Name +
                    "\nOs dados locais do XenaTV não foram removidos.",
                    "Falha na instalação", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static void Install(string target)
        {
            string destination = Path.GetFullPath(target);
            string staging = Path.Combine(Path.GetTempPath(), "XenaTV.Setup." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
                {
                    if (resource == null) throw new InvalidDataException("Pacote interno ausente.");
                    using (ZipArchive archive = new ZipArchive(resource, ZipArchiveMode.Read, false))
                    {
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            if (String.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
                                relative.Split(Path.DirectorySeparatorChar).Any(part => part == ".." || part == ".") ||
                                relative.IndexOf(':') >= 0)
                                throw new InvalidDataException("Caminho inválido dentro do pacote.");

                            string entryPath = Path.GetFullPath(Path.Combine(staging, relative));
                            string stagingPrefix = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            if (!entryPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("O pacote contém um caminho fora da pasta temporária.");

                            if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                            {
                                Directory.CreateDirectory(entryPath);
                                continue;
                            }
                            Directory.CreateDirectory(Path.GetDirectoryName(entryPath));
                            using (Stream input = entry.Open())
                            using (FileStream output = new FileStream(entryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                                input.CopyTo(output);
                        }
                    }
                }

                if (!File.Exists(Path.Combine(staging, "XenaTV.Windows.exe")) ||
                    !File.Exists(Path.Combine(staging, "fixtures", "synthetic-library.m3u")))
                    throw new InvalidDataException("O pacote não contém os arquivos essenciais do aplicativo.");

                Directory.CreateDirectory(destination);
                foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string relative = file.Substring(staging.TrimEnd(Path.DirectorySeparatorChar).Length + 1);
                    string installedFile = Path.Combine(destination, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(installedFile));
                    File.Copy(file, installedFile, true);
                }
            }
            finally
            {
                string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullStaging = Path.GetFullPath(staging);
                if (fullStaging.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(fullStaging).StartsWith("XenaTV.Setup.", StringComparison.Ordinal))
                    Directory.Delete(fullStaging, true);
            }
        }

        private static void CreateStartMenuShortcut(string target, string programsOverride)
        {
            string programs = String.IsNullOrWhiteSpace(programsOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Start Menu", "Programs")
                : programsOverride;
            Directory.CreateDirectory(programs);
            string shortcutPath = Path.Combine(programs, "XenaTV Windows.lnk");
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("Windows Script Host indisponível.");
            object shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
                    null, shell, new object[] { shortcutPath });
                Type shortcutType = shortcut.GetType();
                SetProperty(shortcutType, shortcut, "TargetPath", Path.Combine(target, "Start-XenaTV.cmd"));
                SetProperty(shortcutType, shortcut, "WorkingDirectory", target);
                SetProperty(shortcutType, shortcut, "IconLocation", Path.Combine(target, "XenaTV.Windows.exe") + ",0");
                shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
                    null, shortcut, null);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }

        private static void SetProperty(Type type, object target, string name, object value)
        {
            type.InvokeMember(name, BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance,
                null, target, new[] { value });
        }
    }
}
