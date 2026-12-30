#:project ../PlaywrightMultiTest/PlaywrightMultiTest.csproj
#:property PublishAot=false
// The published demo and a tracker for its browser tests (the one that needs the desktop seeder is skipped), served until the stop file is there: for a browser that PlaywrightMultiTest cannot start,
// such as a real iPhone at BrowserStack (SpawnDev.RTC, Tools/BrowserStackTests.cs, RTC_TESTS + RTC_TUNNEL).
//   dotnet run --file ../Tools/TestSite.cs <wwwroot of the published demo> <port> <stop file>          (from the folder PlaywrightMultiTest: the certificate is read from its assets)
using PlaywrightMultiTest;

if (args.Length < 3) { Console.WriteLine("See the top of this file."); return 2; }
if (File.Exists(args[2])) { Console.WriteLine("The stop file is there already."); return 2; }
var site = new StaticFileServer(args[0], $"https://localhost:{int.Parse(args[1])}/", tracker: true);
site.Start();
Console.WriteLine("serving on port " + args[1]);
for (var until = DateTime.UtcNow.AddHours(1); !File.Exists(args[2]) && site.Running && DateTime.UtcNow < until;) await Task.Delay(500);
await site.Stop();
return 0;
