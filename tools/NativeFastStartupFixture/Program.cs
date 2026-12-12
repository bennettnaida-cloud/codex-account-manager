using System.Reflection;
using System.Diagnostics;
using System.Text.Json;
using CodexAccountManager;

var root = Path.GetFullPath(args[0]);
var fixture = Path.Combine(root, "tools/NativeFastStartupFixture");
var mode = args.Length > 1 ? args[1] : "normal";
if (mode is not ("normal" or "combined" or "late" or "changed")) throw new ArgumentException("Unknown test mode");
var sources = args.Length > 2 ? Path.GetFullPath(args[2]) : Path.Combine(root, ".tools/fast-2413");
var run = Path.Combine(root, ".tools/native-fast-startup-fixture/run-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(run);
// Never connect a test to a pre-existing listener.
using (var reservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 19366))
{ reservation.Server.ExclusiveAddressUse=true; reservation.Start(); }
var bridge = typeof(CodexCliService).Assembly.GetType("CodexAccountManager.CodexNativeFastBridge")!;
const BindingFlags Flags = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
bridge.GetField("_useManagedApiPicker",Flags)!.SetValue(null,true);
async Task<object?> Call(Type type, object? obj, string name, params object?[] arguments)
{
    var result = type.GetMethod(name, Flags)!.Invoke(obj, arguments);
    if (result is Task task) { await task; return task.GetType().GetProperty("Result")?.GetValue(task); }
    return result;
}
var electron = args.Length > 3 ? Path.GetFullPath(args[3]) :
    Path.Combine(root,"macos/node_modules/electron/dist/electron.exe");
var psi = new ProcessStartInfo(electron)
{ UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
psi.ArgumentList.Add(Path.Combine(fixture,"main.cjs")); psi.ArgumentList.Add(run); psi.ArgumentList.Add(mode);
psi.ArgumentList.Add(sources);
psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
using var process = Process.Start(psi)!;
var output = process.StandardOutput.ReadToEndAsync(); var errors=process.StandardError.ReadToEndAsync();
IAsyncDisposable? gate=null, worker=null;
try
{
    using var http = new HttpClient(new HttpClientHandler{UseProxy=false}){Timeout=TimeSpan.FromSeconds(2)};
    string? socket=null;
    for(int i=0;i<100 && socket==null;i++)
    {
        await Task.Delay(100);
        try { using var v=JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:19366/json/version")); socket=v.RootElement.GetProperty("webSocketDebuggerUrl").GetString(); } catch {}
    }
    if(socket==null) throw new Exception("Fixture did not start");
    if(mode=="late") {
        File.WriteAllText(Path.Combine(run,"start"),"start");
        for(int i=0;i<100&&!File.Exists(Path.Combine(run,"result.json"));i++) await Task.Delay(100);
    }
    var gateType=bridge.GetNestedType("RendererStartupGate",Flags)!;
    gate=(IAsyncDisposable)(await Call(gateType,null,"TryConnectAsync",new Uri(socket),19366,CancellationToken.None))!;
    if(gate==null) throw new Exception("Startup gate unavailable");
    File.WriteAllText(Path.Combine(run,"start"),"start");
    var workerType=bridge.GetNestedType("RendererWorker",Flags)!;
    bool ready=false;
    if(mode=="late") {
      var targets=(System.Collections.IEnumerable)(await Call(bridge,null,"ReadAppTargetsAsync",http,19366,CancellationToken.None))!;
      var target=targets.Cast<object>().Single();
      worker=(IAsyncDisposable)(await Call(workerType,null,"ConnectAsync",target,19366,(Action)(()=>ready=false),
        (Action)(()=>ready=true),CancellationToken.None,true,null))!;
      await Call(workerType,worker,"ActivateReadiness");
    }
    for(int i=0;i<150;i++)
    {
        await Task.Delay(100);
        var pending=(Array)(await Call(gateType,gate,"TakePending"))!;
        foreach(var entry in pending)
        {
            var target=entry!.GetType().GetProperty("Target",Flags)!.GetValue(entry);
            if(target!=null && worker==null)
            {
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var id=(string)target.GetType().GetProperty("Id",Flags)!.GetValue(target)!;
                var connection=await Call(gateType,gate,"CreateConnectionFor",id,pending);
                worker=(IAsyncDisposable)(await Call(workerType,null,"ConnectAsync",target,19366,
                    (Action)(()=>ready=false),(Action)(()=>ready=true),deadline.Token,true,connection))!;
                await Call(workerType,worker,"ActivateReadiness");
            }
        }
        await Call(gateType,gate,"ResumeAsync",pending);
        if(worker!=null) { await Call(gateType,gate,"DisarmAsync"); break; }
    }
    if(worker==null) throw new Exception("New page was not gated before execution");
    for(int i=0;i<150&&!File.Exists(Path.Combine(run,"result.json"));i++) await Task.Delay(100);
    var result=JsonDocument.Parse(File.ReadAllText(Path.Combine(run,"result.json")));
    var expectFast=mode is "normal" or "combined";
    if(result.RootElement.GetProperty("fast").GetBoolean()!=expectFast) throw new Exception("Wrong API hook outcome for "+mode);
    if(result.RootElement.GetProperty("loads").GetInt32()!=1) throw new Exception("Renderer unexpectedly reloaded");
    for(int i=0;i<30&&!ready;i++) await Task.Delay(100);
    if(File.ReadAllText(Path.Combine(run,"loads.txt"))!="1") throw new Exception("Renderer unexpectedly reloaded after attachment");
    if(ready!=expectFast) {
      var state=workerType.GetField("_readinessState",Flags)!.GetValue(worker)!;
      Console.WriteLine(JsonSerializer.Serialize(state.GetType().GetFields(Flags).ToDictionary(f=>f.Name,f=>f.GetValue(state))));
      throw new Exception("Bridge did not verify fulfilled/executed same-loader source");
    }
    Console.WriteLine($"PASS: mode={mode}; actual reviewed chunk executed; API Fast={expectFast}; ready={ready}; document loads=1; no client reload.");
}
finally
{
    if(gate!=null) await gate.DisposeAsync();
    if(worker!=null) await worker.DisposeAsync();
    File.WriteAllText(Path.Combine(run,"stop"),"stop");
    using var timeout=new CancellationTokenSource(5000);
    try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree:true); }
    var err=await errors; if(process.ExitCode!=0) Console.WriteLine(err);
}
