# UE 资源读取 —— 详细说明

让 DSH 直接读 Unreal Engine pak 里的资产：列目录、搜路径、读属性、导纹理，全在对话里完成。

## 它解决什么

FModel 是纯 GUI 程序：`App.xaml.cs` 不读命令行参数、没有 IPC、没有插件系统。
想让它做事只能靠人点按钮，或者退化成「截图 + 模拟点击」这种又慢又脆的路子。

本插件绕过界面，用与 FModel 同一个底层库（CUE4Parse）直接读 pak，把能力暴露成 7 个工具。

FModel 依旧有用：确认路径、看预览、人工核对。读什么、怎么读，交给 agent。

## 工具

| 工具 | 作用 |
|---|---|
| `ue_projects` | 列出 FModel 配置里所有已知游戏：名字、目录、UE 版本、有无 AES 密钥、推导出的 pak 目录 |
| `ue_doctor` | 环境诊断：配置文件、pak 数量、密钥、UE 版本、SM4 自检、usmap 映射 |
| `ue_info` | 当前目标的挂载统计：pak 数、路径条目数、扩展名分布、挂载耗时 |
| `ue_ls` | 列单层目录（子目录 + 文件，可按扩展名过滤） |
| `ue_search` | 在全部路径里按子串或正则找资产 |
| `ue_read` | 读单个资产：纹理给尺寸/像素格式，其余给序列化 JSON |
| `ue_export` | 导出：纹理 → PNG，其它 → 完整 JSON |

除 `ue_read` / `ue_export` 外都接受可选 `game` 参数，用来临时切换目标。

## 典型流程

1. `ue_projects` —— 看这台机器上有哪些游戏可以读。
2. `ue_doctor` —— 出问题时先跑它，逐项告诉你哪一步不对。
3. `ue_info` —— 确认挂载（`unloaded: 0`）。
4. `ue_ls` 逐层摸目录，或 `ue_search` 按名字直接找。
5. `ue_read` 看属性（材质的参数名、蓝图的 export 列表等）。
6. `ue_export` 落盘，再用 read / present 交付。

## 目标是怎么确定的

三级解析，前面的覆盖后面的：

1. **命令行参数**：`--game` `--paks` `--key` `--ue` `--mappings`
2. **环境变量**：`UE_GAME` `UE_PAKS_DIR` `UE_AES_KEY` `UE_UE_VERSION` `UE_USMAP`
3. **FModel 的 `%APPDATA%\FModel\AppSettings.json`**：读 `PerDirectory` 里每个游戏的
   `GameDirectory`、`UeVersion`、`AesKeys.mainKey`、`Directories`

拿到游戏根目录后，`uecli` 向下探 pak 目录：根目录本身 → `Content/Paks` → `Paks`
→ `*/Content/Paks` → `*/*/Content/Paks`（最后两条覆盖 `Win64/<Project>/Content/Paks` 这种布局）。

所以「FModel 里能打开的游戏」=「这里能读的游戏」，不需要额外配置。
`ue_info` 返回里的 `source` 字段会逐项说明每个值来自参数、环境变量还是 FModel 配置。

## 加密

大部分游戏的 pak 用标准 AES，提交主密钥即可。有些项目会叠一层「可配置加密」：

- pak 索引的每个条目带一个**策略号**，指向 `算法 × 密钥` 的组合表
- 算法集：AES / SM4 / MLE / RC5 / XTEA / Speck / Salsa20 / Simon / ChaCha20
- 密钥来自主密钥派生，或按**文件名派生**（同一个 pak 里不同文件用不同密钥）

本插件内置了这套表驱动的实现。其中 SM4 需要特别注意：部分项目换了 **S 盒**
（实测某项目 256 项里只有 199 个不同值，不是置换表），拿标准国密代码解出来是乱码。
这套表与派生逻辑在仓库的 `uecli` 里，不在插件 JS 层。

`ue_doctor` 会跑一次 SM4 自检，告诉你引擎本身是否正常。

## 配置

全部可选。写进 `cordis.patch.yml` 的 `config` 下。

| 键 | 默认 | 说明 |
|---|---|---|
| `exePath` | `''` | uecli.exe 路径 |
| `game` | `''` | 默认目标游戏（名字片段） |
| `paksDir` | `''` | pak 目录或游戏根目录 |
| `aesKey` | `''` | AES 主密钥 `0x...`；只在配置里，不进对话 |
| `ueVersion` | `''` | `68812827` 或 `GAME_RocoKingdomWorld` |
| `mappings` | `''` | `.usmap`，给蓝图 / UMG 反序列化用 |
| `outDir` | `~/.dsh/ue-assets/export` | 导出目录 |
| `timeoutMs` | `180000` | 单次调用超时 |

`exePath` 留空时按 `UE_UECLI` 环境变量 → `~/.dsh/ue-assets/uecli.exe` 的顺序找。

## 实测基线

在 **洛克王国：世界（RocoKingdomWorld，UE 68812827）** 上：

- 321 个 pak 全部挂载，`unloaded: 0`（含 54 个 `_P.pak` 热更补丁包）
- 路径条目 1,099,343，去重后 799,077 个不同路径
- 单次挂载约 0.9–1.1 秒
- 扩展名分布：`.uexp` 44 万、`.uasset` 39 万、`.wem` 9.9 万、`.ubulk` 5.3 万、`.umap` 2.9 万

这些数字不是宣传材料，是 `ue_info` 每次调用都会重新量一遍的东西。

## 限制

- **每次调用重新挂载**：约 1 秒。批量找资产请调大 `ue_search` 的 `limit`，不要连发多次调用。
- **只读**：不写 pak、不做 mod 打包。
- **蓝图**：给的是序列化 JSON（类名、属性、函数签名），不是节点图语义还原；配 `mappings` 能读得更完整。
- **网格 / 动画 / 音频**：目前只出元数据 JSON。导出 FBX / WAV 要另加转换路径。
- **平台**：Windows x64。

## 排错

| 现象 | 先看 |
|---|---|
| `找不到 uecli.exe` | 放到 `~/.dsh/ue-assets/uecli.exe`，或设 `exePath` / `UE_UECLI` |
| `找不到 FModel 配置` | 先开一次 FModel 让它生成 `AppSettings.json`，或用 `paksDir` 直接指定 |
| `mounted` 明显小于 pak 总数 | `ue_doctor` 看密钥；有加密 pak 没挂上通常是 key 不对 |
| 资产读出来是乱码 / 解析异常 | 多半是加密策略没命中，`ue_doctor` 的 SM4 自检会提示 |
| 蓝图报 `does not have an export` | 资产其实在补丁包里；确认 `unloaded: 0`。仍失败则缺 `.usmap` 映射 |
