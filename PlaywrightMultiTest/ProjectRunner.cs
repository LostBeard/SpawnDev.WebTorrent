using Microsoft.Playwright;
using SpawnDev.UnitTesting;
using System.Diagnostics;
using System.Text.Json;

namespace PlaywrightMultiTest
{
    public class ProjectRunner
    {
        public static ProjectRunner Instance => GetRunner().GetAwaiter().GetResult()!;
        private static Task<ProjectRunner>? _projectRunner;
        public List<TestableProject> TestableProjects { get; } = new List<TestableProject>();

        /// <summary>
        /// Returns an initialized ProjectRunner singleton
        /// </summary>
        /// <returns></returns>
        static Task<ProjectRunner> GetRunner() => _projectRunner ??= new Func<Task<ProjectRunner>>(async () =>
        {
            var ret = new ProjectRunner();
            await ret.Init().ConfigureAwait(false);
            return ret;
        })();

        /// <summary>
        /// Private consturoctor to prevent external instantiation. The runner should only be created through the GetRunner property which ensures proper initialization.
        /// </summary>
        private ProjectRunner() { }

        /// <summary>
        /// Runs dotnet and waits for it. A run is killed when it has printed NOTHING for <c>PMT_DOTNET_IDLE_SECONDS</c> (default 600: hung), or
        /// past <c>PMT_DOTNET_MAX_SECONDS</c> in all (default 3600). It used to be killed after a flat 300 s, which killed healthy work: a cold first
        /// publish of the demo in a fresh clone (restoring every package) ran past 300 s while still progressing, and PMT then refused the whole
        /// sweep with "no browser page" (Lore, 2026-11-18; the second publish took 35 s).
        /// </summary>
        private static async Task<int> RunDotnetAsync(string args, string workingDir)
        {
            int idleSeconds = int.TryParse(Environment.GetEnvironmentVariable("PMT_DOTNET_IDLE_SECONDS"), out var idl) && idl > 0 ? idl : 600;
            int maxSeconds = int.TryParse(Environment.GetEnvironmentVariable("PMT_DOTNET_MAX_SECONDS"), out var mx) && mx > 0 ? mx : 3600;
            LogStatus($"RunDotnetAsync: dotnet {args.Split(' ')[0]} (killed after {idleSeconds}s without output or {maxSeconds}s in all)");
            var startInfo = new ProcessStartInfo("dotnet", args)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = new Process();
            p.StartInfo = startInfo;
            p.EnableRaisingEvents = true;

            // Use event-based async reads to avoid pipe buffer deadlocks; every line resets the idle clock.
            long lastOutputTicks = Environment.TickCount64;
            p.OutputDataReceived += (_, e) => { if (e.Data != null) Interlocked.Exchange(ref lastOutputTicks, Environment.TickCount64); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Interlocked.Exchange(ref lastOutputTicks, Environment.TickCount64); };

            var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            p.Exited += (_, _) => exitTcs.TrySetResult(true);

            p.Start();
            LogStatus($"RunDotnetAsync: started PID={p.Id}");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // Wait for exit, a silence of idleSeconds (hung) or maxSeconds in all
            long startTicks = Environment.TickCount64;
            string? killReason = null;
            bool exited = false;
            while (!exited)
            {
                var done = await Task.WhenAny(exitTcs.Task, Task.Delay(1000)).ConfigureAwait(false);
                if (done == exitTcs.Task) { exited = true; break; }
                long now = Environment.TickCount64;
                long idleMs = now - Interlocked.Read(ref lastOutputTicks);
                if (idleMs >= idleSeconds * 1000L) killReason = $"no output for {idleMs / 1000}s";
                else if (now - startTicks >= maxSeconds * 1000L) killReason = $"{(now - startTicks) / 1000}s in all";
                if (killReason != null) break;
            }

            if (exited)
            {
                // WaitForExit() with no args can hang if child processes still hold
                // redirected stream handles. Use a short timed wait instead.
                p.WaitForExit(5000);
                LogStatus($"RunDotnetAsync: done PID={p.Id} exit={p.ExitCode}");
                return p.ExitCode;
            }
            else
            {
                LogStatus($"RunDotnetAsync: TIMEOUT ({killReason}), killing PID={p.Id}...");
                Console.WriteLine($"[PMT] dotnet {args.Split(' ')[0]} killed: {killReason} (PMT_DOTNET_IDLE_SECONDS / PMT_DOTNET_MAX_SECONDS)");
                try { p.Kill(entireProcessTree: true); } catch { }
                return -1;
            }
        }
        /// <summary>
        /// Async initialization method for the ProjectRunner. This is where you can perform any setup that needs to happen before tests are enumerated, such as reading configuration files, setting up logging, etc.
        /// </summary>
        /// <returns></returns>
        // Status file for diagnosing startup hangs
        private static readonly string StatusFile = Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "init_status.log");
        private static void LogStatus(string msg)
        {
            var tid = Environment.CurrentManagedThreadId;
            var isPool = Thread.CurrentThread.IsThreadPoolThread;
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [T{tid}{(isPool ? ",pool" : "")}] {msg}";
            Console.Error.WriteLine($"[PlaywrightMultiTest] {msg}");
            try { File.AppendAllText(StatusFile, line + "\n"); } catch { }
        }

        private async Task Init()
        {
            try { File.WriteAllText(StatusFile, ""); } catch { } // clear
            LogStatus("Init() started");

            string[] args = Environment.GetCommandLineArgs();
            // Support both --filter=VALUE and --filter VALUE formats
            var filter = args.LastOrDefault(o => o.StartsWith("--filter="))?.Substring(9);
            if (filter == null)
            {
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--filter")
                    {
                        filter = args[i + 1];
                        break;
                    }
                }
            }

            // The --filter parsing above stays FIRST - some PMT setups do get the arg through, and where it
            // arrives it wins. But when the run goes through `dotnet test`, the NUnit adapter consumes
            // --filter and it never reaches this testhost, so a "scoped" run silently enumerates and runs
            // EVERYTHING (measured here 2026-08-29: `PMT_FILTER=DeselectedRead` ran 1029 tests, and reading
            // that green sweep as evidence about one test was simply wrong). PMT_FILTER is an environment
            // variable, which this process CAN always read, and is the same mechanism ILGPU.ML's PMT uses:
            //     PMT_FILTER=LazyHash dotnet test PlaywrightMultiTest/PlaywrightMultiTest.csproj
            // Matching is SUBSTRING (also matching ILGPU.ML), so a filter can select a whole family by
            // prefix rather than naming one method exactly.
            filter ??= Environment.GetEnvironmentVariable("PMT_FILTER");
            _filter = string.IsNullOrEmpty(filter) ? null : filter;
            if (!string.IsNullOrEmpty(filter)) LogStatus($"Test filter active: '{filter}' (substring match; '|' separates alternatives)");

            // 🔴 THE DESKTOP LANE'S PER-TEST TIMEOUT MUST EXCEED THE LONGEST TEST'S OWN BUDGET, or the
            // harness kills the child BEFORE the test can report what it found.
            //
            // This was 120_000 flat. Interop_LiveSwarm_Sintel_DownloadsPieces waits up to 60s for metadata
            // and then up to 60s for the first byte, so its worst case is 120s of deliberate waiting plus
            // process start and client teardown - i.e. ALWAYS past the cap. MEASURED 2026-09-08: the test
            // reported "Failed ... [2 m 1 s]" with the message "Test run failed", which is this harness's
            // generic text, not the test's. Every carefully-written diagnostic in that test ("no peer
            // connected within 60s", "downloaded 0 bytes from N connected peers") was unreachable BY
            // CONSTRUCTION - the process was killed a moment before it could print one.
            //
            // This is not a timeout raised to let slow code pass: a test that fails fast still fails fast.
            // It only stops the harness truncating a test INSIDE its own declared budget.
            // Override with PMT_DESKTOP_TEST_TIMEOUT_MS when a suite genuinely needs longer.
            var desktopTestTimeoutMs = 180_000;
            var desktopTimeoutEnv = Environment.GetEnvironmentVariable("PMT_DESKTOP_TEST_TIMEOUT_MS");
            if (!string.IsNullOrWhiteSpace(desktopTimeoutEnv) && int.TryParse(desktopTimeoutEnv, out var parsedDesktopTimeout) && parsedDesktopTimeout > 0)
            {
                desktopTestTimeoutMs = parsedDesktopTimeout;
                LogStatus($"Desktop per-test timeout overridden: {desktopTestTimeoutMs} ms");
            }

            LogStatus("Discovering projects...");
            var projects = ProjectDiscovery.GetWorkspaceRoot();
            LogStatus($"Found {projects.Count()} projects");
            // add tests to _tests list based on the projects found. You can use the ProjectDetails to determine what kind of project it is and how to get the tests from it. For example, if it's a Blazor WASM project, you might want to start a Playwright instance and navigate to the app to get the tests. If it's a console app, you might want to run the exe with a specific argument to get the tests.
            // PMT_SKIP_BROWSER=1: desktop tests only (no WASM publish, no page server, no Chrome). The desktop tests bring their own trackers and seeders.
            bool skipBrowser = Environment.GetEnvironmentVariable("PMT_SKIP_BROWSER") == "1";
            foreach (var project in projects)
            {
                if (project.AppProjectType == ProjectType.BlazorWasm && skipBrowser)
                {
                    LogStatus($"Skipping {project.Name} (PMT_SKIP_BROWSER=1): browser lane skipped.");
                    continue;
                }
                if (project.AppProjectType == ProjectType.BlazorWasm)
                {
                    var testableProject = new TestableBlazorWasm
                    {
                        ProjectDetails = project,
                    };
                    TestableProjects.Add(testableProject);

                    var buildTest = new ProjectTest(testableProject, $"Build {project.Name}");
                    testableProject.Tests.Add(buildTest);

                    var indexPath = Path.Combine(testableProject.ProjectDetails.WwwRoot, "index.html");

                    // build a publish version of the app for testing
                    LogStatus($"Publishing {project.Name}...");
                    var pubResult = await RunDotnetAsync($"publish \"{project.CsprojPath}\" -c Release", project.Directory).ConfigureAwait(false);
                    LogStatus($"Publish {project.Name}: exit={pubResult}");
                    if (pubResult != 0 || !File.Exists(indexPath))
                    {
                        // build failed
                        buildTest.SetError();
                        continue;
                    }

                    try
                    {
                        LogStatus("Installing Playwright browsers...");
                        var exitCode = Microsoft.Playwright.Program.Main(new[] { "install" });

                        if (exitCode != 0)
                        {
                            throw new Exception($"Playwright browser installation failed with exit code {exitCode}");
                        }

                        // start a static file server to serve the published output
                        // Fixed port so IndexedDB persists across runs (same origin = same IDB)
                        var _port = 5562;
                        var baseUrl = $"https://localhost:{_port}/";
                        // Start desktop seeder and write config to wwwroot before static server starts
                        if (GlobalSetup.Seeder == null)
                        {
                            try
                            {
                                GlobalSetup.Seeder = new DesktopSeeder();
                                await GlobalSetup.Seeder.StartAsync();
                                LogStatus($"Desktop seeder started: {GlobalSetup.Seeder.MagnetUri?[..Math.Min(80, GlobalSetup.Seeder.MagnetUri?.Length ?? 0)]}");
                            }
                            catch (Exception ex)
                            {
                                LogStatus($"Desktop seeder failed: {ex.Message}");
                                GlobalSetup.Seeder = null;
                            }
                        }
                        if (GlobalSetup.Seeder?.IsSeeding == true)
                            GlobalSetup.Seeder.WriteTestConfig(testableProject.ProjectDetails.WwwRoot);

                        testableProject.Server = new StaticFileServer(testableProject.ProjectDetails.WwwRoot, baseUrl);
                        // start https server to serve the Blazor WASM app
                        testableProject.Server.Start();

                        // create a playwright browser, navigate to the app, and enumerate the tests
                        LogStatus("Creating Playwright instance...");
                        testableProject.Playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                        // launch browser
                        // Use persistent context so IndexedDB, localStorage, and
                        // File System Access permissions survive across test runs.
                        // This enables ShaderDebugService's debug folder persistence.
                        var userDataDir = Path.Combine(Path.GetTempPath(), "SpawnDev.WebTorrent.PlaywrightProfile");
                        Directory.CreateDirectory(userDataDir);
                        // The profile's HTTP cache goes before every run: a stale entry boots dotnet.js and the assemblies of an OLD publish, so
                        // the page runs old code while the run reports on new code (Seven, SpawnDev.RTC, 2026-11-29: an hours-old publish), and a
                        // corrupt entry fails a boot file with net::ERR_CACHE_READ_FAILURE so no browser test runs at all (SpawnDev.GameUI,
                        // 2026-11-26). A run publishes fresh files anyway; site storage (OPFS torrents, IndexedDB) is left alone.
                        foreach (var cacheDir in new[] { "Cache", "Code Cache" })
                        {
                            var cachePath = Path.Combine(userDataDir, "Default", cacheDir);
                            try { if (Directory.Exists(cachePath)) Directory.Delete(cachePath, true); }
                            catch (Exception ex) { LogStatus($"Could not clear the profile's {cacheDir} ({ex.Message}); a stale or corrupt entry there can boot old code or stop the test page"); }
                        }
                        LogStatus($"Launching Chromium (persistent profile: {userDataDir})...");
                        testableProject.BrowserContext = await testableProject.Playwright.Chromium.LaunchPersistentContextAsync(
                            userDataDir,
                            new BrowserTypeLaunchPersistentContextOptions
                            {
                                Headless = false,
                                // Use the installed Google Chrome (NOT Playwright's bundled open-source Chromium,
                                // which ships WITHOUT the proprietary H.264/AAC decoders). Required so <video>
                                // media-streaming tests can actually demux real-world H.264 mp4s (e.g. Sintel);
                                // the bundled Chromium silently stalls at readyState=0 on H.264 with no error.
                                Channel = "chrome",
                                Args = new[]
                                {
                                    // No test here needs a GPU, so Chrome leaves it alone: a run disturbs nobody's measurement, and it works while the
                                    // graphics driver hangs (12-25: a browser that loaded it could not even be ended).
                                    "--disable-gpu",
                                    "--disable-software-rasterizer", // SwiftShader comes in through the Vulkan loader, which loads the driver too
                                    "--disable-gpu-process-for-dx12-info-collection",
                                    "--enable-features=FileSystemAccessPersistentPermission",
                                    "--no-sandbox",
                                    // Auto-grant file system write permission (no prompt)
                                    "--disable-features=FileSystemAccessPermissionPrompt",
                                    "--allow-file-access-from-files",
                                    // Accept exactly the test server's certificate, by its public key: not every PC trusts it (NV1080, 12-31:
                                    // ERR_CERT_AUTHORITY_INVALID, no browser test ran). Chrome honours this only with a user data dir, as here.
                                    $"--ignore-certificate-errors-spki-list={testableProject.Server.CertSpkiSha256Base64}"
                                }
                            }).ConfigureAwait(false);
                        testableProject.Browser = testableProject.BrowserContext.Browser;
                        // Grant all available permissions to avoid prompts
                        await testableProject.BrowserContext.GrantPermissionsAsync(
                            new[] { "clipboard-read", "clipboard-write" }).ConfigureAwait(false);
                        // new page
                        testableProject.Page = await testableProject.BrowserContext.NewPageAsync().ConfigureAwait(false);

                        // Temporary: capture browser console output containing WGSL dumps to a log file
                        var wgslDumpDir = Path.Combine(project.Directory, "..", "PlaywrightMultiTest", "WGSLDumps");
                        Directory.CreateDirectory(wgslDumpDir);
                        var consoleLogPath = Path.Combine(wgslDumpDir, "browser_console.log");
                        File.WriteAllText(consoleLogPath, ""); // clear previous log
                        var wasmDumpChunks = new System.Collections.Generic.List<string>();
                        testableProject.Page.Console += (_, msg) =>
                        {
                            var text = msg.Text;
                            // Capture Wasm binary dumps: collect base64 chunks and write to disk
                            if (text.StartsWith("[Wasm_DUMP]"))
                            {
                                wasmDumpChunks.Add(text.Substring("[Wasm_DUMP]".Length));
                            }
                            else if (text.StartsWith("[Wasm_DUMP_END]") && wasmDumpChunks.Count > 0)
                            {
                                try
                                {
                                    var b64 = string.Join("", wasmDumpChunks);
                                    var bytes = Convert.FromBase64String(b64);
                                    var wasmPath = Path.Combine(wgslDumpDir, $"wasm_dump_{DateTime.Now:HHmmss}.wasm");
                                    File.WriteAllBytes(wasmPath, bytes);
                                    LogStatus($"Wasm binary dumped: {wasmPath} ({bytes.Length} bytes)");
                                }
                                catch (Exception ex) { LogStatus($"Wasm dump failed: {ex.Message}"); }
                                wasmDumpChunks.Clear();
                            }
                            else if (text.StartsWith("[Wasm_DUMP_START]"))
                            {
                                wasmDumpChunks.Clear();
                            }
                            // Only log messages related to WGSL dumps, Wasm worker traces, or errors
                            if (text.Contains("WGSL") || text.Contains("@compute") || text.Contains("@workgroup_size") || text.Contains("WGSL_DUMP") || text.Contains("GLSL_DUMP") || text.Contains("[WasmWorker]") || text.Contains("[Wasm") || text.Contains("CONV2D_TRACE") || text.Contains("TEX_UNIT") || text.Contains("PREPROCESS_TRACE") || text.Contains("LAYER_TRACE") || text.Contains("LOGITS_TRACE") || text.Contains("CPU_LOGITS") || text.Contains("DISP_TRACE") || text.Contains("TF_OFFSET") || msg.Type == "error")
                            {
                                try
                                {
                                    File.AppendAllText(consoleLogPath, $"[{msg.Type}] {text}\n---END_MSG---\n");
                                }
                                catch { }
                            }
                        };

                        // go to the app's unit tests page.
                        var testPageUrl = new Uri(new Uri(baseUrl), testableProject.TestPage).ToString();
                        LogStatus($"Navigating to {testPageUrl}...");
                        await testableProject.Page.GotoAsync(testPageUrl).ConfigureAwait(false);
                        LogStatus("Page loaded, waiting for test table...");

                        // wait for tests to load
                        await testableProject.Page.WaitForSelectorAsync("table.unit-test-ready", new() { Timeout = 30000 }).ConfigureAwait(false);
                        LogStatus("Test table ready");

                        // Enumerate test rows via a single Page.EvaluateAsync round-trip
                        // instead of one IPC per cell. With ~1000+ rows the per-row
                        // approach took 2-5 minutes of dead time after page render;
                        // batch scrape collapses that to sub-second. Per Tuvok's
                        // 2026-04-25 PMT-enumeration-speedup DevComms.
                        var rowsJson = await testableProject.Page.EvaluateAsync<JsonElement>(@"() => {
                            const rows = document.querySelectorAll('table.unit-test-view tbody tr');
                            return Array.from(rows).map(r => ({
                                typeName: r.querySelector('.test-type-name')?.textContent ?? '',
                                methodName: r.querySelector('.test-method-name')?.textContent ?? ''
                            }));
                        }").ConfigureAwait(false);

                        int totalRows = rowsJson.GetArrayLength();
                        for (int i = 0; i < totalRows; i++)
                        {
                            var row = rowsJson[i];
                            var typeName = row.GetProperty("typeName").GetString() ?? "";
                            var methodName = row.GetProperty("methodName").GetString() ?? "";

                            var rowTest = new ProjectTest(testableProject, typeName, methodName, testPageUrl);

                            if (filter != null)
                            {
                                if (!MatchesFilter(rowTest, filter)) continue;
                            _filterSelected++;
                            }

                            testableProject.Tests.Add(rowTest);
                        }
                        LogStatus($"Browser tests enumerated: {testableProject.Tests.Count} tests");

                    }
                    catch (Exception ex)
                    {
                        LogStatus($"Error initializing {project.Name}: {ex.Message}");
                        // The whole browser lane is missing: that must FAIL the run. It used to be logged only, the "Build" test stayed
                        // green and the run reported Passed with no browser test in it (Seven, 2026-12-15: a page that crashed at boot).
                        buildTest.SetError($"{project.Name} published, but its browser lane did not start, so NO browser test ran: {ex.Message}");
                    }
                }
                else if (project.AppProjectType == ProjectType.Exe)
                {
                    // enumerate tests by calling the console app. by default it will return a list of the tests in the exe

                    var testableProject = new TestableConsole
                    {
                        ProjectDetails = project,
                    };
                    TestableProjects.Add(testableProject);

                    var buildTest = new ProjectTest(testableProject, $"Build {project.Name}");
                    testableProject.Tests.Add(buildTest);

                    // build a publish version of the app for testing
                    LogStatus($"Publishing {project.Name}...");
                    var pubResult = await RunDotnetAsync($"publish \"{project.CsprojPath}\" -c Release", project.Directory).ConfigureAwait(false);
                    LogStatus($"Publish {project.Name}: exit={pubResult}");
                    var publishedBinary = project.ExistingPublishBinary;
                    if (pubResult != 0 || string.IsNullOrEmpty(publishedBinary))
                    {
                        // build failed
                        buildTest.SetError();
                        continue;
                    }

                    // get list of tests by running the exe with a specific argument
                    LogStatus($"Enumerating tests from {Path.GetFileName(publishedBinary)}...");
                    var result = await ProcessRunner.Run(publishedBinary).ConfigureAwait(false);
                    LogStatus($"Enumeration done: exit={result.ExitCode}, lines={result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length}");
                    var testList = result.Text.Split(new[] { '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    foreach (var test in testList)
                    {
                        // get test type name
                        var typeName = test.Split(".")[0];

                        // get test method name
                        var methodName = test.Split(".")[1];

                        var rowTest = new ProjectTest(testableProject, typeName!, methodName!);
                        if (filter != null)
                        {
                            if (!MatchesFilter(rowTest, filter)) continue;
                            _filterSelected++;
                        }
                        testableProject.Tests.Add(rowTest);

                        rowTest.TestFunc = async (page) =>
                        {
                            var runArgs = rowTest.Name;
                            var result = await ProcessRunner.Run(publishedBinary, runArgs, timeout: desktopTestTimeoutMs).ConfigureAwait(false);
                            var resultLines = result.Text.Split(new[] { '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                            var testResltTest = resultLines.LastOrDefault(o => o.StartsWith("TEST: "))?.Substring(6);
                            var unitTest = testResltTest != null ? JsonSerializer.Deserialize<UnitTest>(testResltTest) : null;
                            if (unitTest == null)
                            {
                                // 🔴 NEVER THROW AWAY THE CHILD'S OUTPUT HERE. This used to be a bare
                                // `throw new Exception("Test run failed")`, so a desktop test that crashed,
                                // was killed by the timeout above, or wrote a malformed result line reported
                                // FOUR WORDS and nothing else - no exit code, no stdout, no stderr, and no
                                // way to tell those three cases apart. The evidence was sitting in `result`
                                // the whole time and was discarded one line before it was needed.
                                var killedByTimeout = result.ExitCode == -1;
                                var tail = string.Join(Environment.NewLine, resultLines.TakeLast(40));
                                if (string.IsNullOrWhiteSpace(tail)) tail = "(the child produced no output at all)";
                                throw new Exception(
                                    $"Desktop test '{rowTest.Name}' produced no 'TEST: ' result line. "
                                    + (killedByTimeout
                                        ? $"The harness KILLED it after {desktopTestTimeoutMs} ms - this is the harness's "
                                          + "deadline, NOT the test's own verdict. Raise PMT_DESKTOP_TEST_TIMEOUT_MS if the "
                                          + "test legitimately needs longer."
                                        : $"The child exited with code {result.ExitCode}.")
                                    + Environment.NewLine + "Last output from the child:" + Environment.NewLine + tail);
                            }
                            var stateMessage = unitTest.ResultText;
                            rowTest.Result = unitTest.Result;

                            if (rowTest.Result == TestResult.Unsupported)
                            {
                                if (string.IsNullOrWhiteSpace(stateMessage))
                                {
                                    stateMessage = "Skipped";
                                }
                            }
                            else if (rowTest.Result == TestResult.Error)
                            {
                                // ResultText is only "Error"; the exception itself is in Error.
                                if (!string.IsNullOrWhiteSpace(unitTest.Error))
                                {
                                    stateMessage = unitTest.Error;
                                }
                                if (string.IsNullOrWhiteSpace(stateMessage))
                                {
                                    stateMessage = "Failed";
                                }
                                rowTest.ResultMessage = stateMessage;
                                throw new Exception(stateMessage);
                            }
                            else
                            {
                                if (string.IsNullOrWhiteSpace(stateMessage))
                                {
                                    stateMessage = "Success";
                                }
                            }

                            rowTest.ResultMessage = stateMessage;
                            rowTest.Result = unitTest.Result;
                            var nmtt = true;
                        };
                    }

                    var nmt11 = true;
                }
            }
            LogStatus($"Init() complete. Total projects={TestableProjects.Count}, " +
                $"total tests={TestableProjects.Sum(p => p.Tests.Count)}");
            var nmt = true;
        }
        // The run's filter, or null, and how many tests it selected.
        private string? _filter;
        private int _filterSelected;

        IEnumerable<TestCaseData>? _TestCases;
        public IEnumerable<TestCaseData> TestCases => _TestCases ??= GetPlaywrightTasks();

        /// <summary>
        /// Returns all the tests that are found. This is called before StartUp, so you should not rely on any services or infrastructure being available when this is called. You can return any tests you want to run here, and they will be run by the test runner.
        /// </summary>
        /// <returns></returns>
        public IEnumerable<TestCaseData> GetPlaywrightTasks()
        {
            Debug.WriteLine("GetPlaywrightTasks()");
            foreach (var testableProject in TestableProjects)
            {
                foreach (var test in testableProject.Tests)
                {
                    var testCaseData = new TestCaseData(test).SetName(test.Name).SetCategory(test.TestTypeName ?? test.Name);
                    yield return testCaseData;
                }
            }
            // A filter that selects nothing must fail, not pass green: a comma between two names (it is '|' here) ran none of them.
            if (_filter != null && _filterSelected == 0 && TestableProjects.FirstOrDefault() is { } owner)
            {
                var scope = new ProjectTest(owner, "Scope", "FilterSelectedNothing")
                {
                    TestFunc = _ => throw new Exception($"PMT_FILTER='{_filter}' selected 0 tests. It is a substring of the test's type or method name; '|' separates alternatives."),
                };
                yield return new TestCaseData(scope).SetName("Scope.FilterSelectedNothing").SetCategory("Scope");
            }
        }

        /// <summary>
        /// This is called after tests have been enumerated bu before they are run. You can use this to start up any services or infrastructure needed for the tests.
        /// </summary>
        /// <returns></returns>
        public async Task StartUp()
        {
            Debug.WriteLine("StartUp()");
        }

        /// <summary>
        /// This is called after tests have ran. You can use this to stop any services or infrastructure started in StartUp.
        /// </summary>
        /// <returns></returns>
        public async Task Shutdown()
        {
            Debug.WriteLine("Shutdown()");
            foreach (var testableProject in TestableProjects)
            {
                if (testableProject is TestableBlazorWasm blazorProj)
                {
                    try { if (blazorProj.Page != null) await blazorProj.Page.CloseAsync().ConfigureAwait(false); } catch { }
                    try { if (blazorProj.BrowserContext != null) await blazorProj.BrowserContext.CloseAsync().ConfigureAwait(false); } catch { }
                    try { if (blazorProj.Browser != null) await blazorProj.Browser.CloseAsync().ConfigureAwait(false); } catch { }
                    try { blazorProj.Playwright?.Dispose(); } catch { }
                    try { if (blazorProj.Server != null) await blazorProj.Server.Stop().ConfigureAwait(false); } catch { }
                }
                else if (testableProject is TestableConsole consoleProj)
                {
                    // do any cleanup needed for console projects
                }
            }
        }
    
    // Substring match on the full name, the type, or the method. Kept in one place so the two enumeration
    // paths (browser rows and console rows) can never drift apart on what a filter means.
    // "A|B" matches either substring (test names never contain '|'), so one run can scope several families.
    private static bool MatchesFilter(ProjectTest test, string? filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        foreach (var part in filter.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if ((test.Name?.Contains(part, StringComparison.OrdinalIgnoreCase) ?? false)
                || (test.TestTypeName?.Contains(part, StringComparison.OrdinalIgnoreCase) ?? false)
                || (test.TestMethodName?.Contains(part, StringComparison.OrdinalIgnoreCase) ?? false))
                return true;
        }
        return false;
    }
}
}