using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomeworkReminder;

internal sealed record InstalledRuntime(string Version, string? PythonLayout, string? PythonRuntimeId)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public bool Shared => PythonLayout == "shared";

    public static InstalledRuntime Read(string program)
    {
        try
        {
            var path = Path.Combine(program, "installed-runtime.json");
            return JsonSerializer.Deserialize<InstalledRuntime>(File.ReadAllBytes(path), Json)
                ?? throw new IOException("安装版运行库清单为空。");
        }
        catch (JsonException error) { throw new IOException("安装版运行库清单无效。", error); }
    }

    public string PythonExecutable(string program)
    {
        var directory = Shared
            ? SharedPythonDirectory(Directory.GetParent(program)!.FullName)
            : Path.Combine(program, "python");
        if (Shared) CheckPythonDirectory(directory);
        return Path.Combine(directory, "python.exe");
    }

    public string SharedPythonDirectory(string installation)
    {
        if (PythonRuntimeId is not { Length: 64 } id || !Regex.IsMatch(id, @"\A[0-9a-f]{64}\z"))
            throw new IOException("安装版运行库标识无效，请运行完整离线安装包。");
        return Path.Combine(installation, "python-runtime-" + id[..16]);
    }

    public void CheckPythonDirectory(string directory)
    {
        var stamp = Path.Combine(directory, "python-runtime.id");
        if (string.IsNullOrEmpty(PythonRuntimeId) || !File.Exists(stamp) ||
            File.ReadAllText(stamp).Trim() != PythonRuntimeId ||
            !File.Exists(Path.Combine(directory, "python.exe")) ||
            !File.Exists(Path.Combine(directory, "vcruntime140.dll")) ||
            !File.Exists(Path.Combine(directory, "vcruntime140_1.dll")))
            throw new IOException("已安装的运行库缺失或与应用版本不兼容，请运行完整离线安装包。");
    }
}
