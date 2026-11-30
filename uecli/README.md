# uecli

真正读 pak 的那个可执行文件。插件 JS 层只负责把参数翻译成命令行、把 JSON 结果渲染成对话文本。

## 构建

```powershell
# 单文件、自包含（不要求目标机装 .NET）
dotnet publish .\uecli -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o publish
```

产物 `publish/uecli.exe` 约 47 MB。放到 `%USERPROFILE%\.dsh\ue-assets\uecli.exe`，或指给插件配置的 `exePath`。

需要 .NET 10 SDK。只用 framework-dependent 构建也可以（产物 160 KB + 依赖目录），但要目标机有 .NET 10 运行时。

## 命令

```
uecli [info|ls|search|read|export|projects|doctor|selftest] [选项]
```

| 选项 | 说明 |
|---|---|
| `--game <片段>` | 目标游戏（匹配 FModel 配置里的名字） |
| `--paks <目录>` | pak 目录或游戏根目录 |
| `--key <0x...>` | AES 主密钥 |
| `--ue <68812827\|GAME_xxx>` | UE 版本 |
| `--mappings <file.usmap>` | 映射文件（蓝图 / UMG） |
| `--out <目录>` | 导出目录 |
| `--limit <n>` | 返回条数上限 |
| `--ext <.uasset>` | 按扩展名过滤（`ls` / `search`） |
| `--regex` | `search` 用正则 |
| `--dirs-only` | `ls` 只列目录 |
| `--max-bytes <n>` | `read` 的 JSON 截断阈值 |
| `--format auto\|png\|json` | `export` 的格式 |

对应环境变量：`UE_GAME` `UE_PAKS_DIR` `UE_AES_KEY` `UE_UE_VERSION` `UE_USMAP`。

都不给时会去读 FModel 的 `%APPDATA%\FModel\AppSettings.json`。

所有命令输出单行 JSON，`ok` 字段表示成败。

## 代码结构

| 文件 | 内容 |
|---|---|
| `Program.cs` | 命令解析、目标解析（`GameEnv`）、FModel 配置读取、五个读取命令与渲染 |
| `RkwCrypto.cs` | 表驱动的可配置加密：策略表、密钥派生、SM4（含非标准 S 盒）、AES / MLE 调度 |

`RkwCrypto` 只在目标 UE 版本命中 `GAME_RocoKingdomWorld`（68812827）时安装，
其它游戏走 CUE4Parse 的标准 AES 流程，避免误伤。
