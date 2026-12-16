using System.Diagnostics;

namespace PlaywrightMultiTest
{
    [SetUpFixture]
    public class GlobalSetup
    {
        private static Process? _serverProcess;

        /// <summary>Desktop seeder for cross-platform P2P tests.</summary>
        public static DesktopSeeder? Seeder { get; set; }

        [OneTimeSetUp]
        public async Task SetUp()
        {
            Environment.SetEnvironmentVariable("PLAYWRIGHT_ARGS", "--use-fake-ui-for-media-stream --use-fake-device-for-media-stream");

            // Start the WebTorrent ServerApp for integration tests
            await StartServerAppAsync();

            // Desktop seeder is started by ProjectRunner.Init() (after publish, before static server)
            // so the config file is written to wwwroot before the browser loads.
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            // Stop the desktop seeder
            if (Seeder != null)
            {
                await Seeder.DisposeAsync();
                Seeder = null;
            }

            // Stop the ServerApp
            if (_serverProcess != null)
            {
                if (!_serverProcess.HasExited)
                {
                    try { _serverProcess.Kill(entireProcessTree: true); }
                    catch { }
                }
                _serverProcess.Dispose();
                _serverProcess = null;
                Console.Error.WriteLine("[GlobalSetup] ServerApp stopped.");
            }
        }

        private static async Task StartServerAppAsync()
        {
            // Find the ServerApp project
            var current = Directory.GetCurrentDirectory();
            string? serverAppDir = null;

            // Walk up to find the solution root
            var dir = new DirectoryInfo(current);
            while (dir != null)
            {
                var serverProj = Path.Combine(dir.FullName, "SpawnDev.WebTorrent.ServerApp", "SpawnDev.WebTorrent.ServerApp.csproj");
                if (File.Exists(serverProj))
                {
                    serverAppDir = Path.GetDirectoryName(serverProj);
                    break;
                }
                dir = dir.Parent;
            }

            if (serverAppDir == null)
            {
                Console.Error.WriteLine("[GlobalSetup] ServerApp not found — integration tests will skip.");
                return;
            }

            // A ServerApp left behind by a run that was killed answers on the same port. It served every WebTorrent gate from 12-14 to 12-16
            // 2026 in place of the code under test, and locked the build output, with nothing failing.
            using var http = new HttpClient();
            bool answered = false;
            try { using var r = await http.GetAsync("http://localhost:5561"); answered = true; }
            catch (HttpRequestException) { }
            if (answered)
                throw new Exception("Something already answers on http://localhost:5561 (a ServerApp left over from another run?). Stop it first: the tests would run against it, not this build.");

            // Built first, so a build error fails the run and the wait below covers only the start.
            using (var build = Process.Start(new ProcessStartInfo("dotnet", "build -v q -nologo") { WorkingDirectory = serverAppDir, UseShellExecute = false, CreateNoWindow = true })!)
            {
                await build.WaitForExitAsync();
                if (build.ExitCode != 0) throw new Exception($"ServerApp does not build (exit code {build.ExitCode}).");
            }

            Console.Error.WriteLine($"[GlobalSetup] Starting ServerApp from: {serverAppDir}");

            _serverProcess = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet", "run --no-build")
                {
                    WorkingDirectory = serverAppDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
                EnableRaisingEvents = true,
            };

            _serverProcess.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) Console.Error.WriteLine($"[ServerApp] {e.Data}");
            };
            _serverProcess.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null) Console.Error.WriteLine($"[ServerApp-err] {e.Data}");
            };

            _serverProcess.Start();
            _serverProcess.BeginOutputReadLine();
            _serverProcess.BeginErrorReadLine();

            // Wait for the server to be ready (check HTTP port)
            for (int i = 0; i < 30; i++) // up to 30 seconds
            {
                await Task.Delay(1000);
                if (_serverProcess.HasExited) throw new Exception($"ServerApp exited with code {_serverProcess.ExitCode} while starting.");
                try
                {
                    var response = await http.GetAsync("http://localhost:5561");
                    if (response.IsSuccessStatusCode)
                    {
                        Console.Error.WriteLine("[GlobalSetup] ServerApp is ready.");
                        return;
                    }
                }
                catch { }
            }

            throw new Exception("ServerApp did not answer within 30 s.");
        }
    }
}
