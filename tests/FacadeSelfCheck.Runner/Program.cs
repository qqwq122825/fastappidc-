using System.Text;
using Node.Ui.Facade;

var dataRoot = ReadOption(args, "--data")
    ?? Path.Combine(Path.GetTempPath(), "facade-selfcheck");
var rows = int.TryParse(ReadOption(args, "--rows"), out var parsed) ? parsed : 3000;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var (passed, report) = await FacadeSelfCheck.RunAsync(dataRoot, rows, timeout.Token).ConfigureAwait(false);

Console.Write(report);
if (args.Contains("--report"))
{
    var path = Path.Combine(AppContext.BaseDirectory, "benchmark.txt");
    await File.WriteAllTextAsync(path, report, new UTF8Encoding(false)).ConfigureAwait(false);
    Console.WriteLine($"report={path}");
}
return passed ? 0 : 1;

static string? ReadOption(string[] values, string name)
{
    var index = Array.IndexOf(values, name);
    return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
}
