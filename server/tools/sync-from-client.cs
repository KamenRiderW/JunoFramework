// 从客户端仓库同步两边共用的代码到 shared。在服务器仓库里运行（.NET 10 的单文件程序）：
//   dotnet run tools/sync-from-client.cs              同步
//   dotnet run tools/sync-from-client.cs -- --check   只检查 shared/ 和客户端的一不一样（不一样时退出码 1，不改文件）
//   客户端仓库默认在服务器仓库旁边（../client），可以用 --client <路径> 或环境变量 JUNOFRAMEWORK_CLIENT_DIR 改。
// 拷：客户端 Assets/Scripts/Shared/ 下的 .cs → shared/（保留子目录）；客户端 ServerExport/ → shared/ServerExport/（有的话）。
// 写：shared/SOURCE.txt（客户端的提交、当时有没有没提交的改动）、shared/MANIFEST.txt（每个文件的 SHA-256；服务器编译时按它查 shared/ 没被手改）。
// shared/ 只能由这个脚本改：改共用的代码要去客户端仓库改（协议先在 Unity 里点"转换协议"），再同步。
// 顺带生成服务器自己的存档消息：src/JunoFramework.Server.Logic 下各模块文件夹里的 .proto，用客户端仓库的 protoc（Tools/protoc，
// 和运行库同一个版本）生成 C#，放在 .proto 旁边的 Generated/ 里；src/JunoFramework.Server.Logic/SAVES_MANIFEST.txt 记着 .proto 和生成的文件的 SHA-256，
// 编译时按它核对（改了 .proto 没重新生成、手改了生成的文件，编译不过）。--check 也查生成的和现在的 .proto 对不对得上。
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

const string SourceFile = "SOURCE.txt";
const string ManifestFile = "MANIFEST.txt";
const string SavesManifestFile = "SAVES_MANIFEST.txt";

var options = args.ToList();
bool checkOnly = options.Remove("--check");
string? clientArg = null;
int at = options.IndexOf("--client");
if (at >= 0 && at + 1 < options.Count) clientArg = options[at + 1];

string? serverRoot = FindServerRoot(Directory.GetCurrentDirectory());
if (serverRoot == null) return Fail("找不到服务器仓库（往上找不到 JunoFramework.Server.sln）：在服务器仓库里运行。");
string clientRoot = Path.GetFullPath(clientArg ?? Environment.GetEnvironmentVariable("JUNOFRAMEWORK_CLIENT_DIR") ?? Path.Combine(serverRoot, "..", "client"));
string clientShared = Path.Combine(clientRoot, "Assets", "Scripts", "Shared");
if (!Directory.Exists(clientShared)) return Fail($"找不到客户端仓库的 {clientShared}（用 --client <路径> 或环境变量 JUNOFRAMEWORK_CLIENT_DIR 指定客户端仓库）。");
string sharedDir = Path.Combine(serverRoot, "shared");

// 应有的文件：相对 shared/ 的路径（/ 分隔）→ 内容
var wanted = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
AddFolder(clientShared, "", "*.cs");
string export = Path.Combine(clientRoot, "ServerExport");
if (Directory.Exists(export)) AddFolder(export, "ServerExport/", "*");

// 现在的文件
var existing = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
if (Directory.Exists(sharedDir))
    foreach (string file in Directory.GetFiles(sharedDir, "*", SearchOption.AllDirectories))
    {
        string relative = Relative(sharedDir, file);
        if (relative != SourceFile && relative != ManifestFile) existing[relative] = File.ReadAllBytes(file);
    }

var added = wanted.Keys.Where(k => !existing.ContainsKey(k)).ToList();
var removed = existing.Keys.Where(k => !wanted.ContainsKey(k)).ToList();
var changed = wanted.Keys.Where(k => existing.TryGetValue(k, out var old) && !old.AsSpan().SequenceEqual(wanted[k])).ToList();
string manifest = Manifest(wanted, "shared/ 下每个文件的 SHA-256。服务器编译时按它核对（JunoFramework.Shared.csproj）。");
string manifestPath = Path.Combine(sharedDir, ManifestFile);
bool manifestOk = File.Exists(manifestPath) && File.ReadAllText(manifestPath) == manifest;

// 存档消息：.proto（相对 src/JunoFramework.Server.Logic/）→ 内容；应有的生成文件 → 内容
string logicDir = Path.Combine(serverRoot, "src", "JunoFramework.Server.Logic");
var saveProtos = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
foreach (string file in Directory.GetFiles(logicDir, "*.proto", SearchOption.AllDirectories))
    if (!InBuildOutput(logicDir, file)) saveProtos[Relative(logicDir, file)] = File.ReadAllBytes(file);
var wantedSaves = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
string? saveError = GenerateSaves(clientRoot, logicDir, saveProtos.Keys, wantedSaves);
if (saveError != null) return Fail(saveError);
var existingSaves = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
foreach (string file in Directory.GetFiles(logicDir, "*.cs", SearchOption.AllDirectories))
    if (!InBuildOutput(logicDir, file) && Path.GetFileName(Path.GetDirectoryName(file)) == "Generated") existingSaves[Relative(logicDir, file)] = File.ReadAllBytes(file);
var savesAdded = wantedSaves.Keys.Where(k => !existingSaves.ContainsKey(k)).ToList();
var savesRemoved = existingSaves.Keys.Where(k => !wantedSaves.ContainsKey(k)).ToList();
var savesChanged = wantedSaves.Keys.Where(k => existingSaves.TryGetValue(k, out var old) && !old.AsSpan().SequenceEqual(wantedSaves[k])).ToList();
var savesManifestFiles = new SortedDictionary<string, byte[]>(saveProtos, StringComparer.Ordinal);
foreach (var pair in wantedSaves) savesManifestFiles[pair.Key] = pair.Value;
string savesManifest = Manifest(savesManifestFiles, "存档消息的 .proto 和生成的 C# 的 SHA-256（相对 src/JunoFramework.Server.Logic/）。编译时按它核对（JunoFramework.Server.Logic.csproj）。");
string savesManifestPath = Path.Combine(logicDir, SavesManifestFile);
bool savesManifestOk = File.Exists(savesManifestPath) && File.ReadAllText(savesManifestPath) == savesManifest;

if (checkOnly)
{
    bool sharedOk = added.Count + removed.Count + changed.Count == 0 && manifestOk;
    bool savesOk = savesAdded.Count + savesRemoved.Count + savesChanged.Count == 0 && savesManifestOk;
    if (sharedOk) Console.WriteLine($"[Sync] shared/ 和客户端仓库（{clientRoot}）一致，{wanted.Count} 个文件。");
    else
    {
        Console.WriteLine($"[Sync] shared/ 和客户端仓库（{clientRoot}）不一致：新加 {added.Count}、删掉 {removed.Count}、改了 {changed.Count}{(manifestOk ? "" : "，MANIFEST.txt 要重写")}。");
        foreach (string path in added) Console.WriteLine($"  + {path}");
        foreach (string path in removed) Console.WriteLine($"  - {path}");
        foreach (string path in changed) Console.WriteLine($"  * {path}");
    }
    if (savesOk) Console.WriteLine($"[Sync] 存档消息生成的 C# 和 .proto 一致，{saveProtos.Count} 个 .proto。");
    else
    {
        Console.WriteLine($"[Sync] 存档消息生成的 C# 和 .proto 对不上：新加 {savesAdded.Count}、删掉 {savesRemoved.Count}、改了 {savesChanged.Count}{(savesManifestOk ? "" : $"，{SavesManifestFile} 要重写")}。");
        foreach (string path in savesAdded) Console.WriteLine($"  + {path}");
        foreach (string path in savesRemoved) Console.WriteLine($"  - {path}");
        foreach (string path in savesChanged) Console.WriteLine($"  * {path}");
    }
    if (sharedOk && savesOk) return 0;
    Console.WriteLine("  同步：dotnet run tools/sync-from-client.cs");
    return 1;
}

// 同步
Directory.CreateDirectory(sharedDir);
foreach (string path in removed) File.Delete(Path.Combine(sharedDir, path));
foreach (string dir in Directory.GetDirectories(sharedDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
    if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
foreach (string path in added.Concat(changed))
{
    string target = Path.Combine(sharedDir, path);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllBytes(target, wanted[path]);
}
WriteIfChanged(manifestPath, manifest);

string commit = Git(clientRoot, "rev-parse HEAD").Trim();
var dirty = Git(clientRoot, "status --porcelain -- Assets/Scripts/Shared ServerExport").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
var source = new StringBuilder();
source.Append("# 由 tools/sync-from-client.cs 写的，不要手改。shared/ 下的文件来自客户端仓库的这个提交。\n");
source.Append($"client_commit: {(commit.Length > 0 ? commit : "unknown")}\n");
source.Append(dirty.Count == 0 ? "client_uncommitted: none\n" : $"client_uncommitted: {dirty.Count} file(s) had uncommitted changes when synced\n");
foreach (string line in dirty) source.Append($"  {line}\n");
WriteIfChanged(Path.Combine(sharedDir, SourceFile), source.ToString());

Console.WriteLine($"[Sync] 从 {clientRoot} 同步完成：{wanted.Count} 个文件，新加 {added.Count}、删掉 {removed.Count}、改了 {changed.Count}；客户端提交 {(commit.Length >= 8 ? commit[..8] : commit)}" +
                  (dirty.Count > 0 ? $"（有 {dirty.Count} 个没提交的改动，正式发布前先在客户端仓库提交再同步）" : "") + "。");
foreach (string path in added) Console.WriteLine($"  + {path}");
foreach (string path in removed) Console.WriteLine($"  - {path}");
foreach (string path in changed) Console.WriteLine($"  * {path}");

// 存档消息
foreach (string path in savesRemoved) File.Delete(Path.Combine(logicDir, path));
foreach (string path in savesAdded.Concat(savesChanged))
{
    string target = Path.Combine(logicDir, path);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllBytes(target, wantedSaves[path]);
}
foreach (string path in savesRemoved)
{
    string? dir = Path.GetDirectoryName(Path.Combine(logicDir, path));
    if (dir != null && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
}
WriteIfChanged(savesManifestPath, savesManifest);
Console.WriteLine($"[Sync] 存档消息：{saveProtos.Count} 个 .proto，生成的 C# 新加 {savesAdded.Count}、删掉 {savesRemoved.Count}、改了 {savesChanged.Count}。");
foreach (string path in savesAdded) Console.WriteLine($"  + {path}");
foreach (string path in savesRemoved) Console.WriteLine($"  - {path}");
foreach (string path in savesChanged) Console.WriteLine($"  * {path}");
return 0;

// 用客户端仓库的 protoc 把每个存档消息的 .proto 生成 C#，放进 wanted（键是 .proto 所在目录的 Generated/ 下的路径）。出错返回原因。
static string? GenerateSaves(string clientRoot, string logicDir, IEnumerable<string> protos, SortedDictionary<string, byte[]> wanted)
{
    var list = protos.ToList();
    if (list.Count == 0) return null;
    string protoc = Path.Combine(clientRoot, "Tools", "protoc", "bin", "protoc.exe");
    string include = Path.Combine(clientRoot, "Tools", "protoc", "include");
    if (!File.Exists(protoc)) return $"找不到客户端仓库的 protoc（{protoc}）：生成存档消息要用它（见客户端仓库 Tools/protoc/README.md）。";
    foreach (string relative in list)
    {
        string source = Path.Combine(logicDir, relative);
        string text = File.ReadAllText(source);
        if (!text.Contains("package junoframework.save.", StringComparison.Ordinal) || !text.Contains("option csharp_namespace", StringComparison.Ordinal))
            return $"{relative}：存档消息的 .proto 要写 package junoframework.save.<模块>; 和 option csharp_namespace（生成到模块自己的命名空间）。";
        string output = Path.Combine(Path.GetTempPath(), "junoframework-saves-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        try
        {
            var start = new ProcessStartInfo(protoc)
            {
                WorkingDirectory = Path.GetDirectoryName(source)!, // 输入的文件名按 -I . 映射（和客户端的协议转换一样）
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string arg in new[] { "-I", ".", "-I", include, "--csharp_out=" + output, Path.GetFileName(source) }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { /* 刚好退出了 */ }
                return $"{relative}：protoc 一分钟还没跑完，已结束它。";
            }
            process.WaitForExit();
            if (process.ExitCode != 0) return $"{relative}：protoc 失败（退出码 {process.ExitCode}）：{(stderr.Result + stdout.Result).Trim()}";
            var files = Directory.GetFiles(output, "*.cs");
            if (files.Length != 1) return $"{relative}：protoc 生成了 {files.Length} 个文件（应该是 1 个）。";
            string folder = Relative(logicDir, Path.GetDirectoryName(source)!);
            wanted[(folder == "." ? "" : folder + "/") + "Generated/" + Path.GetFileName(files[0])] = File.ReadAllBytes(files[0]);
        }
        finally
        {
            try { Directory.Delete(output, true); } catch (IOException) { /* 临时目录，删不掉不要紧 */ }
        }
    }
    return null;
}

static bool InBuildOutput(string root, string file)
{
    string first = Relative(root, file).Split('/')[0];
    return first == "bin" || first == "obj";
}

void AddFolder(string folder, string prefix, string pattern)
{
    foreach (string file in Directory.GetFiles(folder, pattern, SearchOption.AllDirectories))
    {
        if (file.EndsWith(".meta", StringComparison.Ordinal) || file.EndsWith(".asmdef", StringComparison.Ordinal)) continue;
        wanted[prefix + Relative(folder, file)] = File.ReadAllBytes(file);
    }
}

static string Manifest(SortedDictionary<string, byte[]> files, string what)
{
    var sb = new StringBuilder();
    sb.Append($"# 由 tools/sync-from-client.cs 写的，不要手改：{what}\n");
    foreach (var pair in files) sb.Append($"{Convert.ToHexString(SHA256.HashData(pair.Value))} {pair.Key}\n");
    return sb.ToString();
}

static void WriteIfChanged(string path, string text)
{
    if (File.Exists(path) && File.ReadAllText(path) == text) return;
    File.WriteAllText(path, text, new UTF8Encoding(false));
}

static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

static string? FindServerRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "JunoFramework.Server.sln"))) return dir.FullName;
    return null;
}

static string Git(string repo, string arguments)
{
    try
    {
        var start = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        // 两条流都异步读（只同步读 stdout 的话，git 往 stderr 写满缓冲区时两边互相等），超时就结束它
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10_000))
        {
            try { process.Kill(); } catch (InvalidOperationException) { /* 刚好退出了 */ }
            return "";
        }
        process.WaitForExit();
        _ = errors.Result;
        return process.ExitCode == 0 ? output.Result : "";
    }
    catch (Exception)
    {
        return "";
    }
}

static int Fail(string message)
{
    Console.Error.WriteLine("[Sync] " + message);
    return 1;
}
