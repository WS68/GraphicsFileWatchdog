using System.Text.Json;
using System.Diagnostics;
using System.Text;

var resultPath = Path.Combine(Environment.CurrentDirectory, "captured.json");
await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(new
{
    WorkingDirectory = Environment.CurrentDirectory,
    Arguments = args
}));

var recordInvocationIndex = Array.IndexOf(args, "--record-invocation");
var copyIndex = Array.IndexOf(args, "--copy");
if (args.Length > 0 && args[0] == "--error-boundary")
{
    var bytes = Encoding.UTF8.GetBytes(new string('a', 65_535) + "😀tail");
    await Console.OpenStandardError().WriteAsync(bytes);
    Environment.ExitCode = 7;
    return;
}
if (args.Length >= 3 && args[0] == "--error-text")
{
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    var encoding = Encoding.GetEncoding(int.Parse(args[1]));
    var bytes = encoding.GetBytes("Ошибка: тест\nsecond 世界\n");
    await Console.OpenStandardError().WriteAsync(bytes);
    Environment.ExitCode = int.Parse(args[2]);
    return;
}
if (copyIndex >= 0 && copyIndex + 2 < args.Length)
{
    File.Copy(args[copyIndex + 1], args[copyIndex + 2], overwrite: true);
}

if (recordInvocationIndex >= 0)
{
    var exitCode = recordInvocationIndex + 1 < args.Length ? int.Parse(args[recordInvocationIndex + 1]) : 0;
    var block = new string('o', 4096);
    for (var index = 0; index < 1024; index++)
    {
        await Console.Out.WriteLineAsync(block);
        await Console.Error.WriteLineAsync(block);
    }
    await Console.Out.FlushAsync();
    await Console.Error.FlushAsync();
    Environment.ExitCode = exitCode;
    return;
}

if (args.Length >= 3 && args[0] == "--tracked")
{
    var trackingDirectory = args[1];
    Directory.CreateDirectory(trackingDirectory);
    using var mutex = new Mutex(false, "GraphicsFileWatchdog.ProcessStub.Tracking");
    mutex.WaitOne();
    var activePath = Path.Combine(trackingDirectory, "active.txt");
    var maximumPath = Path.Combine(trackingDirectory, "maximum.txt");
    var active = File.Exists(activePath) ? int.Parse(File.ReadAllText(activePath)) : 0;
    active++;
    File.WriteAllText(activePath, active.ToString());
    var maximum = File.Exists(maximumPath) ? int.Parse(File.ReadAllText(maximumPath)) : 0;
    File.WriteAllText(maximumPath, Math.Max(maximum, active).ToString());
    if (args.Length >= 4)
        File.AppendAllLines(Path.Combine(trackingDirectory, "invocations.txt"), [Path.GetFullPath(args[3])]);
    mutex.ReleaseMutex();
    try
    {
        await Task.Delay(TimeSpan.FromMilliseconds(int.Parse(args[2])));
        if (args.Length >= 5) File.Copy(args[3], args[4], overwrite: true);
    }
    catch (Exception exception)
    {
        await File.WriteAllTextAsync(Path.Combine(trackingDirectory, "error.txt"), exception.ToString());
        throw;
    }
    finally
    {
        mutex.WaitOne();
        active = int.Parse(File.ReadAllText(activePath)) - 1;
        File.WriteAllText(activePath, active.ToString());
        mutex.ReleaseMutex();
    }
    return;
}

if (args.Length > 0 && args[0] == "--child")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
}

if (args.Length > 1 && args[0] == "--hang")
{
    await File.WriteAllTextAsync(args[1], Environment.ProcessId.ToString());
    await Task.Delay(Timeout.InfiniteTimeSpan);
}

if (args.Length > 0 && args[0] == "--parent")
{
    var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--child \"{args[1]}\"")
    {
        UseShellExecute = false,
        WorkingDirectory = Environment.CurrentDirectory
    }) ?? throw new InvalidOperationException("Could not start child process.");
    await File.WriteAllTextAsync(args[1], child.Id.ToString());
    await Task.Delay(Timeout.InfiniteTimeSpan);
}

if (args.Length > 0 && args[0] == "--streams")
{
    var exitCode = args.Length > 1 ? int.Parse(args[1]) : 0;
    var block = new string('o', 4096);
    for (var index = 0; index < 1024; index++)
    {
        await Console.Out.WriteLineAsync(block);
        await Console.Error.WriteLineAsync(block);
    }
    await Console.Out.FlushAsync();
    await Console.Error.FlushAsync();
    Environment.ExitCode = exitCode;
}
