# dsh-ue-assets

> Read assets inside Unreal Engine `.pak` files straight from DeepSeek Harness — list directories, search paths, inspect properties, export textures to PNG and objects to JSON. No FModel window, no clicking.

给 DSH 一个能直接读 Unreal Engine pak 的入口：列目录、搜路径、读资产属性、把纹理导成 PNG、把对象导成 JSON。
**不需要打开 FModel**，也不需要人在界面里点任何东西。

已在 **洛克王国：世界（RocoKingdomWorld，UE 68812827）** 上实测：
321 个 pak 全部挂载（含 54 个 `_P.pak` 热更补丁包），去重后 799,077 个路径，单次挂载约 0.9 秒。

---

## 为什么不是"操作 FModel"

FModel 是个纯 GUI 程序：`App.xaml.cs` 不读命令行参数、没有 IPC、没有插件系统、也没有 HTTP 接口。
让它"自动化"只有一条路——模拟人点按钮或者截图识别，又慢又脆。

这个插件绕过它：用与 FModel **同一个底层库**（CUE4Parse）直接读 pak，把能力暴露成 7 个工具。
FModel 仍然有用——用它确认路径、看预览、做人工核对；读什么、怎么读，交给 agent。

---

## 安装

```sh
dsh plugin add github:hanbingzhiyao/dsh-ue-assets
```

装完后还需要一个 `uecli.exe`（真正干活的 .NET 程序）：

```powershell
# 方式 A：从 Release 下载 win-x64 单文件（约 47MB，不需要装 .NET）
#   https://github.com/hanbingzhiyao/dsh-ue-assets/releases/latest/download/uecli.exe
#   放到 %USERPROFILE%\.dsh\ue-assets\uecli.exe

# 方式 B：自己构建（需要 .NET 10 SDK）
$dotnet = "$env:USERPROFILE\.dotnet10\dotnet.exe"
& $dotnet publish .\uecli -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
Copy-Item .\publish\uecli.exe "$env:USERPROFILE\.dsh\ue-assets\uecli.exe"
```

插件按 `exePath` 配置 → `UE_UECLI` 环境变量 → `~/.dsh/ue-assets/uecli.exe` 的顺序找它。

---

## 目标游戏怎么确定

**不用手填**。`uecli` 按下面的顺序自己找：

1. 命令行参数：`--game` / `--paks` / `--key` / `--ue` / `--mappings`
2. 环境变量：`UE_GAME` / `UE_PAKS_DIR` / `UE_AES_KEY` / `UE_UE_VERSION` / `UE_USMAP`
3. **FModel 的 `%APPDATA%\FModel\AppSettings.json`** —— 读 `PerDirectory` 里的 `GameDirectory`、`UeVersion`、`AesKeys.mainKey`，再向下探 `Content/Paks`

所以只要 FModel 里能打开某个游戏，这个插件就能读同一个游戏，一行配置都不用写。
多游戏时用 `game` 参数切换（FModel 里的名字片段即可）。

---

## 工具

| 工具 | 作用 |
|---|---|
| `ue_projects` | 列出 FModel 配置里所有已知游戏：名字、目录、UE 版本、是否有 AES 密钥、推导出的 pak 目录 |
| `ue_doctor` | 环境诊断：配置文件、pak 数量、密钥、UE 版本、SM4 自检、usmap |
| `ue_info` | 当前目标的挂载统计：pak 数、路径条目数、扩展名分布、挂载耗时 |
| `ue_ls` | 列单层目录（子目录 + 文件，可按扩展名过滤） |
| `ue_search` | 在全部路径里按子串或正则找资产 |
| `ue_read` | 读单个资产：纹理给尺寸/像素格式，其余给序列化 JSON |
| `ue_export` | 导出：纹理 → PNG，其它 → 完整 JSON |

典型顺序：`ue_projects`（有哪些游戏）→ `ue_info`（能不能挂上）→ `ue_ls` / `ue_search`（找）→ `ue_read`（看）→ `ue_export`（落盘）。

---

## 配置

全部可选。写进 `cordis.patch.yml` 的 `config` 下，或留给自动推导。

| 键 | 默认 | 说明 |
|---|---|---|
| `exePath` | `''` | uecli.exe 路径；留空按上面的顺序自动找 |
| `game` | `''` | 默认目标游戏（名字片段）；留空用 FModel 里唯一的那个 |
| `paksDir` | `''` | pak 目录或游戏根目录；留空从 FModel 推导 |
| `aesKey` | `''` | AES 主密钥 `0x...`；留空从 FModel 读（只在配置里走，不进对话） |
| `ueVersion` | `''` | `68812827` 或 `GAME_RocoKingdomWorld` |
| `mappings` | `''` | `.usmap` 映射文件，用于蓝图 / UMG 反序列化 |
| `outDir` | `~/.dsh/ue-assets/export` | 导出目录 |
| `timeoutMs` | `180000` | 单次调用超时 |

---

## 关于加密（为什么它比"普通 pak 阅读器"多一点）

大部分游戏的 pak 用标准 AES，提交密钥即可。有些项目会加一层「可配置加密」：索引里每个条目带一个策略号，
指向 `算法 × 密钥` 的组合表，算法可能是 AES / SM4 / MLE / RC5 / XTEA / Speck / Salsa20 / Simon / ChaCha20。

本插件内置了这套表驱动的解密实现，其中包括 **SM4**。纯标准国密在部分项目上解出来是乱码，
因为对方换了 S 盒（实测某项目的 S 盒 256 项里只有 199 个不同值，不是置换表）——这套表已经在仓库里。

---

## 限制

- **每次调用重新挂载**：约 1 秒开销，不适合高频循环。要批量找资产请调大 `ue_search` 的 `limit`，不要连发多次。
- **只读**：不写 pak、不做 mod 打包。
- **蓝图**：`ue_read` 给的是序列化 JSON（类名、属性、函数签名），不是节点图语义还原；要给力的话配 `mappings`。
- **网格 / 动画 / 音频**：目前只出元数据 JSON；导出 FBX / WAV 需要另加转换路径。
- **平台**：Windows x64（uecli 是 win-x64 单文件）。

---

## 许可

MIT
