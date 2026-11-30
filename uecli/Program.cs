using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using SkiaSharp;
using STJ = System.Text.Json;

namespace uecli;

/// <summary>
/// 通用 Unreal Engine pak 读取器。
/// 一条命令完成「挂载 pak → 操作 → 单行 JSON 输出」，供上层 Agent 插件解析。
///
/// 目标游戏通过三种途径确定，优先级从高到低：
///   1. 命令行：--paks / --key / --ue / --mappings / --game
///   2. 环境变量：UE_PAKS_DIR / UE_AES_KEY / UE_UE_VERSION / UE_USMAP / UE_GAME
///   3. FModel 配置：%APPDATA%\FModel\AppSettings.json 的 PerDirectory 节点
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerSettings JsonOpts = new()
    {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        NullValueHandling = NullValueHandling.Ignore,
        MaxDepth = 12,
        Formatting = Formatting.None,
    };

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 重定向时可能失败，忽略 */ }

        try
        {
            var (command, positional, options) = ParseArgs(args);

            if (command is "help" or "-h" or "?" or "--help")
                return EmitHelp();

            if (command == "selftest")
                return Emit(RkwCrypto.SelfTest(out var detail)
                    ? new { ok = true, detail }
                    : new { ok = false, error = detail });

            if (command == "projects")
                return Projects();

            if (command == "doctor")
                return Doctor(options);

            var env = GameEnv.Resolve(options);
            var started = Stopwatch.StartNew();
            var provider = Open(env);
            var mountMs = started.ElapsedMilliseconds;

            return command switch
            {
                "info" => Info(provider, env, mountMs),
                "ls" => List(provider, positional, options, mountMs),
                "search" => Search(provider, positional, options, mountMs),
                "read" => Read(provider, positional, options),
                "export" => Export(provider, positional, options, env),
                _ => Emit(new { ok = false, error = $"unknown command '{command}'", hint = "uecli help" }),
            };
        }
        catch (EnvException e)
        {
            return Emit(new { ok = false, error = e.Message, hint = e.Hint });
        }
        catch (Exception e)
        {
            return Emit(new { ok = false, error = $"{e.GetType().Name}: {e.Message.Split('\n')[0]}" });
        }
    }

    // ─────────────────────────── 参数与环境 ───────────────────────────

    private static (string command, List<string> positional, Dictionary<string, string> options) ParseArgs(string[] args)
    {
        var command = args.Length == 0 ? "info" : args[0].ToLowerInvariant();
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--"))
            {
                positional.Add(args[i]);
                continue;
            }

            var token = args[i][2..];
            var eq = token.IndexOf('=');
            if (eq >= 0)
            {
                options[token[..eq]] = token[(eq + 1)..];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                options[token] = args[++i];
            }
            else
            {
                options[token] = "true";
            }
        }

        return (command, positional, options);
    }

    private static DefaultFileProvider Open(GameEnv env)
    {
        var provider = new DefaultFileProvider(
            env.PaksDir,
            SearchOption.TopDirectoryOnly,
            true,
            new VersionContainer(env.Version));

        // 只有洛克王国世界用了自定义加密管线；其它游戏走标准 AES。
        if (env.NeedsCustomCrypto)
            RkwCrypto.Install(provider);

        if (!string.IsNullOrWhiteSpace(env.Usmap) && File.Exists(env.Usmap))
        {
            try
            {
                // 1.2.x 的 FileUsmapTypeMappingsProvider 在构造时就把整个文件读进内存，无需再 LoadAsync。
                provider.MappingsContainer = new CUE4Parse.MappingsProvider.Usmap.FileUsmapTypeMappingsProvider(env.Usmap!);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"usmap load failed: {e.Message}");
            }
        }

        provider.Initialize();

        if (!string.IsNullOrWhiteSpace(env.AesKey))
            provider.SubmitKey(new FGuid(), new FAesKey(env.AesKey!));

        provider.Mount();
        return provider;
    }

    // ─────────────────────────── 命令实现 ───────────────────────────

    private static int EmitHelp() => Emit(new
    {
        ok = true,
        usage = "uecli <command> [args] [--options]",
        commands = new object[]
        {
            new { name = "info", desc = "挂载统计、扩展名分布、当前解析到的游戏来源" },
            new { name = "ls", desc = "列单层目录：uecli ls <path> [--ext .uasset] [--limit 200] [--dirs-only]" },
            new { name = "search", desc = "按子串或正则搜路径：uecli search <pattern> [--regex] [--ext] [--limit 50]" },
            new { name = "read", desc = "读资产属性：uecli read <path> [--maxBytes 20000]" },
            new { name = "export", desc = "导出资产：uecli export <path> [--format auto|png|json] [--out DIR]" },
            new { name = "projects", desc = "列出 FModel 配置里所有已知游戏（不挂载）" },
            new { name = "doctor", desc = "诊断环境：FModel 配置、pak 数量、密钥、依赖" },
            new { name = "selftest", desc = "SM4 引擎自检" },
        },
        targetOptions = new object[]
        {
            new { name = "--game", desc = "按名字/路径片段从 FModel 配置里选游戏" },
            new { name = "--paks", desc = "pak 目录，或游戏根目录（自动向下找 Content/Paks）" },
            new { name = "--key", desc = "AES 主密钥，形如 0x..." },
            new { name = "--ue", desc = "UE 版本：数字（68812827）或 EGame 名（GAME_RocoKingdomWorld）" },
            new { name = "--mappings", desc = "usmap 映射文件路径，用于蓝图/UMG 反序列化" },
        },
    });

    private static int Projects()
    {
        var games = FModelConfig.Load();
        var list = games.Select(g => new
        {
            name = g.GameName,
            dir = g.GameDirectory,
            ueVersion = g.UeVersion,
            ueVersionName = g.UeVersion > 0 ? ((EGame)g.UeVersion).ToString() : null,
            hasKey = !string.IsNullOrWhiteSpace(g.MainKey),
            paksDir = DiscoverPaksDir(g.GameDirectory),
        }).ToList();

        return Emit(new
        {
            ok = true,
            settingsPath = FModelConfig.AppSettingsPath,
            settingsFound = File.Exists(FModelConfig.AppSettingsPath),
            count = list.Count,
            games = list,
        });
    }

    private static int Doctor(Dictionary<string, string> options)
    {
        var games = FModelConfig.Load();
        var env = TryResolve(options, out var resolveError);

        var checks = new List<(string name, bool pass, string detail, bool optional)>();
        void Check(string name, bool pass, string detail, bool optional = false) =>
            checks.Add((name, pass, detail, optional));

        Check("fmodel-settings", File.Exists(FModelConfig.AppSettingsPath), FModelConfig.AppSettingsPath);
        Check("fmodel-games", games.Count > 0, $"{games.Count} game(s) in PerDirectory");
        Check("paks-dir", env != null && Directory.Exists(env.PaksDir), env?.PaksDir ?? resolveError ?? "unresolved");

        if (env != null)
        {
            var pakCount = Directory.Exists(env.PaksDir)
                ? Directory.GetFiles(env.PaksDir, "*.pak", SearchOption.TopDirectoryOnly).Length
                : 0;
            Check("pak-files", pakCount > 0, $"{pakCount} .pak");
            Check("aes-key", !string.IsNullOrWhiteSpace(env.AesKey),
                string.IsNullOrWhiteSpace(env.AesKey) ? "missing (only fine for unencrypted paks)" : "present");
            Check("ue-version", env.Version != 0, $"{env.Version} ({(int)env.Version})");
        }

        var sm4 = RkwCrypto.SelfTest(out var sm4Detail);
        Check("sm4-selftest", sm4, sm4Detail);
        // usmap 只影响蓝图/UMG 反序列化，缺了不算环境故障。
        Check("usmap", !string.IsNullOrWhiteSpace(env?.Usmap) && File.Exists(env!.Usmap),
            string.IsNullOrWhiteSpace(env?.Usmap) ? "not set (optional; blueprints/UMG need one)" : env!.Usmap!,
            optional: true);

        return Emit(new
        {
            ok = checks.Where(c => !c.optional).All(c => c.pass),
            env = env == null
                ? null
                : new { env.PaksDir, env.GameName, ueVersion = (int)env.Version, hasKey = !string.IsNullOrWhiteSpace(env.AesKey), env.Source },
            checks = checks.Select(c => new { name = c.name, pass = c.pass, detail = c.detail, optional = c.optional }).ToList(),
        });
    }

    private static int Info(DefaultFileProvider provider, GameEnv env, long mountMs)
    {
        var extensions = provider.Files.Keys
            .GroupBy(k => Path.GetExtension(k).ToLowerInvariant())
            .OrderByDescending(g => g.Count())
            .Take(15)
            .Select(g => new { ext = g.Key, count = g.Count() })
            .ToList();

        var unique = new HashSet<string>(provider.Files.Keys, StringComparer.OrdinalIgnoreCase);

        return Emit(new
        {
            ok = true,
            mounted = provider.MountedVfs.Count,
            unloaded = provider.UnloadedVfs.Count,
            entries = provider.Files.Count,
            uniquePaths = unique.Count,
            mountMs,
            game = env.GameName,
            paksDir = env.PaksDir,
            ueVersion = (int)env.Version,
            ueVersionName = env.Version.ToString(),
            encrypted = !string.IsNullOrWhiteSpace(env.AesKey),
            source = env.Source,
            extensions,
        });
    }

    private static int List(DefaultFileProvider provider, List<string> positional, Dictionary<string, string> options, long mountMs)
    {
        var limit = IntOption(options, "limit", 200);
        var ext = Option(options, "ext");
        var dirsOnly = options.ContainsKey("dirs-only");

        var prefix = positional.Count > 0 ? positional[0].Trim('/') : string.Empty;
        if (prefix.Length > 0) prefix += "/";

        var dirs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in provider.Files.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = key[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                dirs.Add(rest[..slash] + "/");
                continue;
            }

            if (ext is { Length: > 0 } && !key.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                continue;

            files.Add(rest);
        }

        var dirList = dirs.Take(limit).ToList();
        var fileList = dirsOnly
            ? []
            : files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();

        return Emit(new
        {
            ok = true,
            path = prefix.TrimEnd('/'),
            dirCount = dirs.Count,
            fileCount = files.Count,
            dirs = dirList,
            files = fileList,
            truncated = dirs.Count > dirList.Count || files.Count > fileList.Count,
            mountMs,
        });
    }

    private static int Search(DefaultFileProvider provider, List<string> positional, Dictionary<string, string> options, long mountMs)
    {
        if (positional.Count == 0)
            return Emit(new { ok = false, error = "search 需要 pattern 参数" });

        var pattern = positional[0];
        var limit = IntOption(options, "limit", 50);
        var ext = Option(options, "ext");
        var useRegex = options.ContainsKey("regex");

        Regex? regex = null;
        if (useRegex)
        {
            try { regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
            catch (Exception e) { return Emit(new { ok = false, error = $"正则无效: {e.Message}" }); }
        }

        var hits = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;

        foreach (var key in provider.Files.Keys)
        {
            if (ext is { Length: > 0 } && !key.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                continue;

            var matched = regex?.IsMatch(key) ?? key.Contains(pattern, StringComparison.OrdinalIgnoreCase);
            if (!matched) continue;

            total++;
            if (seen.Add(key) && hits.Count < limit) hits.Add(key);
        }

        return Emit(new { ok = true, pattern, total, shown = hits.Count, results = hits, mountMs });
    }

    private static int Read(DefaultFileProvider provider, List<string> positional, Dictionary<string, string> options)
    {
        if (positional.Count == 0)
            return Emit(new { ok = false, error = "read 需要资产路径" });

        var maxBytes = IntOption(options, "maxBytes", 20000);
        var path = positional[0];
        var key = path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ? path[..^7] : path;
        var fullKey = key + ".uasset";

        if (!provider.Files.ContainsKey(fullKey))
            return Emit(new { ok = false, error = "not found", path = fullKey });

        var obj = provider.LoadPackageObject(key);

        if (obj is UTexture texture)
        {
            var decoded = TextureDecoder.Decode(texture, ETexturePlatform.DesktopMobile);
            return Emit(new
            {
                ok = true,
                path = fullKey,
                type = obj.ExportType,
                width = decoded.Width,
                height = decoded.Height,
                pixelFormat = decoded.PixelFormat.ToString(),
                bytes = decoded.Data.Length,
            });
        }

        var json = JsonConvert.SerializeObject(obj, JsonOpts);
        var truncated = json.Length > maxBytes;

        return Emit(new
        {
            ok = true,
            path = fullKey,
            type = obj.ExportType,
            jsonLength = json.Length,
            truncated,
            json = truncated ? json[..maxBytes] : json,
        });
    }

    private static int Export(DefaultFileProvider provider, List<string> positional, Dictionary<string, string> options, GameEnv env)
    {
        if (positional.Count == 0)
            return Emit(new { ok = false, error = "export 需要资产路径" });

        var outDir = Option(options, "out") ?? env.OutDir;
        var format = (Option(options, "format") ?? "auto").ToLowerInvariant();
        var path = positional[0];
        var key = path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ? path[..^7] : path;
        var fullKey = key + ".uasset";

        if (!provider.Files.ContainsKey(fullKey))
            return Emit(new { ok = false, error = "not found", path = fullKey });

        Directory.CreateDirectory(outDir);
        var stem = Path.GetFileName(key);
        var obj = provider.LoadPackageObject(key);

        if (format is "auto" or "png" && obj is UTexture texture)
        {
            var decoded = TextureDecoder.Decode(texture, ETexturePlatform.DesktopMobile);
            var colorType = decoded.PixelFormat switch
            {
                EPixelFormat.PF_B8G8R8A8 => SKColorType.Bgra8888,
                _ => SKColorType.Rgba8888,
            };

            var info = new SKImageInfo(decoded.Width, decoded.Height, colorType, SKAlphaType.Unpremul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(decoded.Data, 0, bitmap.GetPixels(), decoded.Data.Length);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);

            var outPath = Path.Combine(outDir, stem + ".png");
            using (var stream = File.Create(outPath)) data.SaveTo(stream);

            return Emit(new
            {
                ok = true,
                path = fullKey,
                type = obj.ExportType,
                format = "png",
                width = decoded.Width,
                height = decoded.Height,
                outPath,
                bytes = new FileInfo(outPath).Length,
            });
        }

        var json = JsonConvert.SerializeObject(obj, new JsonSerializerSettings
        {
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            NullValueHandling = NullValueHandling.Ignore,
            MaxDepth = 12,
            Formatting = Formatting.Indented,
        });

        var jsonPath = Path.Combine(outDir, stem + ".json");
        File.WriteAllText(jsonPath, json, new UTF8Encoding(false));

        return Emit(new
        {
            ok = true,
            path = fullKey,
            type = obj.ExportType,
            format = "json",
            outPath = jsonPath,
            bytes = json.Length,
        });
    }

    // ─────────────────────────── 工具函数 ───────────────────────────

    private static string? Option(Dictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && value is not { Length: 0 } ? value : null;

    private static int IntOption(Dictionary<string, string> options, string name, int fallback) =>
        options.TryGetValue(name, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;

    private static string? Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static GameEnv? TryResolve(Dictionary<string, string> options, out string? error)
    {
        try
        {
            error = null;
            return GameEnv.Resolve(options);
        }
        catch (EnvException e)
        {
            error = e.Message;
            return null;
        }
    }

    /// <summary>从游戏根目录向下找 pak 目录，覆盖常见布局。</summary>
    internal static string? DiscoverPaksDir(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;

        static bool HasPaks(string dir)
        {
            try
            {
                return Directory.Exists(dir) &&
                       Directory.GetFiles(dir, "*.pak", SearchOption.TopDirectoryOnly).Length > 0;
            }
            catch { return false; }
        }

        if (HasPaks(root)) return root;

        var probes = new List<string>
        {
            Path.Combine(root, "Content", "Paks"),
            Path.Combine(root, "Paks"),
        };

        // Win64/<Project>/Content/Paks 与 <Project>/Content/Paks 两类布局
        try
        {
            foreach (var level1 in Directory.GetDirectories(root))
            {
                probes.Add(Path.Combine(level1, "Content", "Paks"));
                foreach (var level2 in Directory.GetDirectories(level1))
                    probes.Add(Path.Combine(level2, "Content", "Paks"));
            }
        }
        catch { /* 权限不足就只试固定路径 */ }

        foreach (var probe in probes)
            if (HasPaks(probe)) return probe;

        return null;
    }

    private static int Emit(object payload)
    {
        Console.WriteLine(JsonConvert.SerializeObject(payload, JsonOpts));
        return 0;
    }
}

// ─────────────────────────── 目标环境解析 ───────────────────────────

internal sealed class EnvException(string message, string hint) : Exception(message)
{
    public string Hint { get; } = hint;
}

/// <summary>FModel AppSettings.json 里的一个游戏条目（PerDirectory 的一个值）。</summary>
internal sealed class FModelGame
{
    public string GameName { get; set; } = "";
    public string GameDirectory { get; set; } = "";
    public long UeVersion { get; set; }
    public string? MainKey { get; set; }
    public List<string> Directories { get; } = [];
}

internal static class FModelConfig
{
    public static string AppSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FModel",
        "AppSettings.json");

    public static List<FModelGame> Load()
    {
        var list = new List<FModelGame>();
        if (!File.Exists(AppSettingsPath)) return list;

        try
        {
            using var doc = JsonDocument.Parse(
                File.ReadAllText(AppSettingsPath, Encoding.UTF8),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

            if (!doc.RootElement.TryGetProperty("PerDirectory", out var per) ||
                per.ValueKind != JsonValueKind.Object)
                return list;

            foreach (var prop in per.EnumerateObject())
            {
                var v = prop.Value;
                if (v.ValueKind != JsonValueKind.Object) continue;

                var game = new FModelGame
                {
                    GameDirectory = Str(v, "GameDirectory") ?? prop.Name,
                    GameName = Str(v, "GameName") ?? Path.GetFileName(prop.Name),
                };

                if (v.TryGetProperty("UeVersion", out var ue))
                {
                    if (ue.ValueKind == JsonValueKind.Number) game.UeVersion = ue.GetInt64();
                    else if (ue.ValueKind == JsonValueKind.String && long.TryParse(ue.GetString(), out var n)) game.UeVersion = n;
                }

                if (v.TryGetProperty("AesKeys", out var keys) &&
                    keys.TryGetProperty("mainKey", out var mk) &&
                    mk.ValueKind == JsonValueKind.String)
                    game.MainKey = mk.GetString();

                if (v.TryGetProperty("Directories", out var dirs) && dirs.ValueKind == JsonValueKind.Array)
                    foreach (var d in dirs.EnumerateArray())
                        if (d.ValueKind == JsonValueKind.String && d.GetString() is { Length: > 0 } s)
                            game.Directories.Add(s);

                list.Add(game);
            }
        }
        catch { /* 配置损坏就当作没有，让调用方走命令行参数 */ }

        return list;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
}

internal sealed class GameEnv
{
    public string PaksDir { get; private init; } = "";
    public string? AesKey { get; private init; }
    public EGame Version { get; private init; }
    public string? Usmap { get; private init; }
    public string OutDir { get; private init; } = "";
    public string GameName { get; private init; } = "";
    public string Source { get; private init; } = "";

    public bool NeedsCustomCrypto =>
        Version == EGame.GAME_RocoKingdomWorld || (int)Version == 68812827;

    public static GameEnv Resolve(Dictionary<string, string> options)
    {
        var games = FModelConfig.Load();
        var notes = new List<string>();

        var wantedGame = Opt(options, "game");
        var paks = Opt(options, "paks");
        var key = Opt(options, "key");
        var ueRaw = Opt(options, "ue");
        var usmap = Opt(options, "mappings");
        var outDir = Opt(options, "out");

        FModelGame? picked = null;
        if (wantedGame != null)
        {
            picked = games.FirstOrDefault(g =>
                Contains(g.GameName, wantedGame) ||
                Contains(g.GameDirectory, wantedGame));
            if (picked == null)
                throw new EnvException(
                    $"FModel 配置里没有匹配 '{wantedGame}' 的游戏",
                    "uecli projects 查看可用游戏，或用 --paks 直接指定 pak 目录");
        }
        else if (paks == null && games.Count > 0)
        {
            picked = games[0];
            notes.Add($"game auto-picked '{picked.GameName}'");
        }

        // pak 目录
        if (paks == null && picked != null)
        {
            paks = Program.DiscoverPaksDir(picked.GameDirectory);
            if (paks == null)
                throw new EnvException(
                    $"在 '{picked.GameDirectory}' 下没找到 Content/Paks",
                    "用 --paks 指定 pak 目录");
            notes.Add("paks from FModel config");
        }
        else if (paks != null)
        {
            var discovered = Program.DiscoverPaksDir(paks);
            if (discovered != null && !string.Equals(discovered, paks, StringComparison.OrdinalIgnoreCase))
            {
                notes.Add("paks resolved from game root");
                paks = discovered;
            }
        }

        if (string.IsNullOrWhiteSpace(paks))
            throw new EnvException(
                "没有可用的 pak 目录",
                "传 --paks <pak目录>，或先让 FModel 打开一次游戏（配置会写进 %APPDATA%\\FModel\\AppSettings.json）");

        if (!Directory.Exists(paks))
            throw new EnvException($"pak 目录不存在: {paks}", "检查路径；uecli doctor 可列出 FModel 已知游戏");

        // 显式给了 --paks 时也尝试回填 FModel 的密钥/版本：路径包含关系优先，其次只有一个游戏时直接用它。
        if (picked == null && games.Count > 0 && (key == null || ueRaw == null))
        {
            picked = games.FirstOrDefault(g =>
                         Contains(paks!, g.GameDirectory) || Contains(g.GameDirectory, paks!))
                     ?? (games.Count == 1 ? games[0] : null);

            if (picked != null)
                notes.Add($"game '{picked.GameName}' matched for key/version lookup");
        }

        // 密钥
        if (key == null && picked != null && !string.IsNullOrWhiteSpace(picked.MainKey))
        {
            key = picked.MainKey;
            notes.Add("aes key from FModel config");
        }
        else if (key != null)
        {
            notes.Add("aes key from argument/env");
        }

        // UE 版本
        EGame version;
        if (ueRaw != null)
        {
            version = ParseVersion(ueRaw);
            notes.Add("ue version from argument/env");
        }
        else if (picked != null && picked.UeVersion > 0)
        {
            version = (EGame)picked.UeVersion;
            notes.Add("ue version from FModel config");
        }
        else
        {
            version = Enum.TryParse<EGame>("GAME_Latest", out var latest) ? latest : default;
            notes.Add("ue version defaulted to GAME_Latest");
        }

        outDir ??= Path.Combine(Path.GetTempPath(), "uecli-export");
        notes.Add($"out dir '{outDir}'");

        return new GameEnv
        {
            PaksDir = paks!,
            AesKey = key,
            Version = version,
            Usmap = usmap,
            OutDir = outDir,
            GameName = picked?.GameName ?? Path.GetFileName(Path.GetDirectoryName(paks!.TrimEnd('\\', '/')))!,
            Source = string.Join("; ", notes),
        };
    }

    private static EGame ParseVersion(string raw)
    {
        raw = raw.Trim();
        if (long.TryParse(raw, out var numeric)) return (EGame)numeric;
        if (Enum.TryParse<EGame>(raw, true, out var named)) return named;
        throw new EnvException($"无法识别的 UE 版本 '{raw}'", "用数字版本（如 68812827）或 EGame 名（如 GAME_RocoKingdomWorld）");
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string? Opt(Dictionary<string, string> options, string name)
    {
        if (options.TryGetValue(name, out var v) && v is { Length: > 0 } && v != "true") return v;
        var env = Environment.GetEnvironmentVariable("UE_" + name.ToUpperInvariant().Replace('-', '_'));
        return string.IsNullOrWhiteSpace(env) ? null : env;
    }
}
