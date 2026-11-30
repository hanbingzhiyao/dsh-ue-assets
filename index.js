/**
 * dsh-ue-assets —— 让 DSH 直接读取 Unreal Engine 的 pak 资源，不需要打开 FModel。
 *
 * 架构：本插件只做编排，真正的挂载 / 解密 / 解码在 uecli.exe 里（CUE4Parse）。
 * 单次调用 = 一次进程 = 一次全量挂载（约 1 秒），换取零常驻进程、零状态泄漏。
 *
 * 目标游戏不写死：uecli 会按
 *   命令行参数 → 环境变量 → FModel 的 AppSettings.json（PerDirectory）
 * 的顺序自己找 pak 目录、AES 密钥和 UE 版本。本插件只负责把用户/模型的意图翻成参数。
 */
import { spawn } from 'node:child_process'
import { existsSync } from 'node:fs'
import { homedir } from 'node:os'
import { join } from 'node:path'

export const name = 'dsh-ue-assets'
export const inject = ['tools']

const HOME_DIR = join(homedir(), '.dsh', 'ue-assets')

const DEFAULTS = {
  /** uecli.exe 路径。留空则依次尝试 ~/.dsh/ue-assets/uecli.exe、UE_UECLI 环境变量。 */
  exePath: '',
  /** 默认目标游戏（FModel 配置里的名字片段，或 pak 目录）。留空 = 自动用 FModel 里唯一的游戏。 */
  game: '',
  /** pak 目录或游戏根目录。留空 = 从 FModel 配置推导。 */
  paksDir: '',
  /** AES 主密钥（0x...）。留空 = 从 FModel 配置读。 */
  aesKey: '',
  /** UE 版本：数字（68812827）或 EGame 名（GAME_RocoKingdomWorld）。留空 = 从 FModel 配置读。 */
  ueVersion: '',
  /** .usmap 映射文件，用于蓝图 / UMG 反序列化。 */
  mappings: '',
  /** 导出目录，默认 ~/.dsh/ue-assets/export。 */
  outDir: '',
  /** 单次调用超时（毫秒）。 */
  timeoutMs: 180000,
}

let settings = { ...DEFAULTS, outDir: join(HOME_DIR, 'export') }

function applyConfig(config) {
  const next = { ...DEFAULTS, outDir: join(HOME_DIR, 'export') }
  if (config && typeof config === 'object') {
    for (const key of Object.keys(DEFAULTS)) {
      const value = config[key]
      if (key === 'timeoutMs') {
        if (Number.isFinite(value) && value > 0) next.timeoutMs = value
        continue
      }
      if (typeof value === 'string' && value.trim()) next[key] = value.trim()
    }
  }
  if (!next.exePath) next.exePath = process.env.UE_UECLI || ''
  settings = next
}

/** 找可用的 uecli.exe：显式配置 → UE_UECLI → 插件数据目录。 */
function resolveExe() {
  const candidates = [
    settings.exePath,
    process.env.UE_UECLI || '',
    join(HOME_DIR, 'uecli.exe'),
  ].filter(Boolean)

  for (const candidate of candidates) {
    if (existsSync(candidate)) return candidate
  }
  return null
}

const EXE_HINT = [
  '还没找到 uecli.exe。二选一：',
  `  1) 把 uecli.exe 放到 ${join(HOME_DIR, 'uecli.exe')}`,
  '  2) 在插件配置里设置 exePath（或设环境变量 UE_UECLI）指向已构建的 uecli.exe',
  'uecli.exe 可从本插件 GitHub Release 下载（win-x64 单文件，约 47MB，无需装 .NET）：',
  '  https://github.com/hanbingzhiyao/dsh-ue-assets/releases/latest/download/uecli.exe',
].join('\n')

/** 把「这次要看哪个游戏」翻成 uecli 的目标参数；密钥只从配置走，不进对话。 */
function targetArgs(args = {}) {
  const argv = []
  const game = str(args.game) || settings.game
  const paks = str(args.paksDir) || settings.paksDir
  const ue = str(args.ueVersion) || settings.ueVersion

  if (game) argv.push('--game', game)
  if (paks) argv.push('--paks', paks)
  if (settings.aesKey) argv.push('--key', settings.aesKey)
  if (ue) argv.push('--ue', ue)
  if (settings.mappings) argv.push('--mappings', settings.mappings)
  return argv
}

function str(value) {
  return typeof value === 'string' && value.trim() ? value.trim() : ''
}

/** 执行 uecli 并把最后一行 JSON 解析成对象；任何失败都折成 { ok:false, error }。 */
function runUecli(args) {
  return new Promise((resolve) => {
    const exe = resolveExe()
    if (!exe) {
      resolve({ ok: false, error: EXE_HINT })
      return
    }

    let child
    try {
      child = spawn(exe, args, { windowsHide: true })
    } catch (error) {
      resolve({ ok: false, error: `启动 uecli 失败：${error instanceof Error ? error.message : String(error)}` })
      return
    }

    let stdout = ''
    let stderr = ''
    let settled = false
    let timer

    const finish = (value) => {
      if (settled) return
      settled = true
      if (timer) clearTimeout(timer)
      resolve(value)
    }

    timer = setTimeout(() => {
      try { child.kill() } catch { /* 已经退出 */ }
      finish({ ok: false, error: `uecli 超过 ${Math.round(settings.timeoutMs / 1000)} 秒仍未返回，已终止。` })
    }, settings.timeoutMs)

    child.stdout.setEncoding('utf8')
    child.stderr.setEncoding('utf8')
    child.stdout.on('data', (chunk) => { stdout += chunk })
    child.stderr.on('data', (chunk) => { stderr += chunk })
    child.on('error', (error) => finish({ ok: false, error: `启动 uecli 失败：${error.message}` }))
    child.on('close', (code) => {
      const line = stdout.split(/\r?\n/).map((s) => s.trim()).filter(Boolean).pop()
      if (!line) {
        finish({ ok: false, error: stderr.trim().slice(0, 500) || `uecli 没有输出（exit ${code}）` })
        return
      }
      try {
        finish(JSON.parse(line))
      } catch {
        finish({ ok: false, error: `uecli 输出不是 JSON（exit ${code}）：${line.slice(0, 300)}` })
      }
    })
  })
}

// ------------------------------------------------------------------ 渲染

function renderInfo(value) {
  if (value.ok === false) return `失败：${value.error}`
  const lines = [
    `游戏：${value.game || '(未命名)'} · UE ${value.ueVersionName || value.ueVersion}`,
    `pak 挂载 ${value.mounted} 个，未挂载 ${value.unloaded} 个，耗时 ${value.mountMs}ms`,
    `路径条目 ${value.entries.toLocaleString()} 条，去重后 ${value.uniquePaths.toLocaleString()} 个不同路径`,
  ]
  if (Array.isArray(value.extensions) && value.extensions.length) {
    lines.push('扩展名分布：' + value.extensions.map((e) => `${e.ext || '(无)'}×${e.count}`).join('  '))
  }
  return lines.join('\n')
}

function renderList(value) {
  if (value.ok === false) return `失败：${value.error}`
  const where = value.path || '(根)'
  const head = `${where}  —  ${value.dirCount} 个目录 / ${value.fileCount} 个文件${value.truncated ? '（已截断）' : ''}`
  const lines = [head]
  if (value.dirs.length) lines.push('目录：', ...value.dirs.map((d) => `  ${d}`))
  if (value.files.length) lines.push('文件：', ...value.files.map((f) => `  ${f}`))
  if (!value.dirs.length && !value.files.length) lines.push('  （该路径下没有匹配项）')
  return lines.join('\n')
}

function renderSearch(value) {
  if (value.ok === false) return `失败：${value.error}`
  const head = `匹配 ${value.total} 条，显示 ${value.shown} 条（pattern=${JSON.stringify(value.pattern)}）`
  if (!value.results.length) return head + '\n  （无结果）'
  return [head, ...value.results.map((item, i) => `  ${String(i + 1).padStart(2)}. ${item}`)].join('\n')
}

function renderRead(value) {
  if (value.ok === false) return `失败：${value.error}`
  if (typeof value.width === 'number') {
    return [
      `${value.path}`,
      `类型 ${value.type} · ${value.width}×${value.height} · ${value.pixelFormat} · ${value.bytes.toLocaleString()} 字节`,
      '要看图请用 ue_export（format=png）。',
    ].join('\n')
  }
  const lines = [
    `${value.path}`,
    `类型 ${value.type} · JSON ${value.jsonLength.toLocaleString()} 字节${value.truncated ? '（已截断，要全文用 ue_export format=json）' : ''}`,
  ]
  lines.push(value.json)
  return lines.join('\n')
}

function renderExport(value) {
  if (value.ok === false) return `失败：${value.error}`
  const dims = typeof value.width === 'number' ? ` · ${value.width}×${value.height}` : ''
  return `已导出 ${value.format}${dims} · ${value.bytes.toLocaleString()} 字节\n${value.outPath}`
}

function renderProjects(value) {
  if (value.ok === false) return `失败：${value.error}`
  if (!value.count) {
    return `FModel 里还没有任何游戏配置。先用 FModel 打开一次游戏，或用 --paks 直接指定 pak 目录。\n配置文件：${value.settingsPath}`
  }
  const lines = [`FModel 配置里发现 ${value.count} 个游戏：`]
  for (const g of value.games) {
    lines.push(
      `  · ${g.name}`,
      `      路径 ${g.dir}`,
      `      UE ${g.ueVersionName || g.ueVersion}${g.hasKey ? ' · 有 AES 密钥' : ' · 无密钥（可能未加密）'}`,
      `      pak  ${g.paksDir || '(没找到 Content/Paks)'}`,
    )
  }
  lines.push('调用其它 ue_* 工具时传 game 参数即可切换目标。')
  return lines.join('\n')
}

function renderDoctor(value) {
  const lines = []
  if (value.env) {
    lines.push(
      `目标：${value.env.GameName || '(未命名)'} · UE ${value.env.ueVersion}`,
      `pak 目录：${value.env.PaksDir}`,
      `密钥：${value.env.hasKey ? '已加载' : '无'}`,
    )
  }
  if (Array.isArray(value.checks)) {
    lines.push('检查项：')
    for (const c of value.checks) {
      const mark = c.pass ? '✓' : c.optional ? '·' : '✗'
      lines.push(`  ${mark} ${c.name} — ${c.detail}`)
    }
  }
  if (value.ok === false && !value.checks) lines.push(`失败：${value.error}`)
  return lines.join('\n')
}

function defineTool({ name: toolName, description, parameters, render, run }) {
  return {
    name: toolName,
    description,
    parameters: parameters || { type: 'object', properties: {} },
    output: {
      schema: { type: 'object' },
      render: (_args, value) => [{ type: 'text', text: render(value) }],
    },
    execute: async (args = {}) => run(args && typeof args === 'object' ? args : {}),
  }
}

const GAME_PARAM = {
  type: 'string',
  description: '目标游戏：FModel 配置里的名字片段（如 "洛克"）或游戏根目录。留空用插件配置/唯一游戏。',
}

// ------------------------------------------------------------------ 工具

function registerTools(ctx) {
  const disposers = []
  const add = (definition) => {
    if (typeof ctx.tools.register !== 'function') return
    disposers.push(ctx.tools.register(definition))
  }

  add(defineTool({
    name: 'ue_projects',
    description:
      '列出 FModel 配置里所有已知的 UE 游戏（名字、游戏目录、UE 版本、是否有 AES 密钥、推导出的 pak 目录）。'
      + '不知道能读哪些游戏、或 ue_info 报找不到 pak 时先调它。',
    render: renderProjects,
    run: () => runUecli(['projects']),
  }))

  add(defineTool({
    name: 'ue_doctor',
    description:
      '诊断 UE 资源读取环境：FModel 配置文件是否存在、找到了几个游戏、pak 目录与 pak 数量、AES 密钥、UE 版本、'
      + 'SM4 引擎自检、usmap 映射。读取失败或挂载数量异常时先调它定位。',
    parameters: { type: 'object', properties: { game: GAME_PARAM } },
    render: renderDoctor,
    run: (args) => runUecli(['doctor', ...targetArgs(args)]),
  }))

  add(defineTool({
    name: 'ue_info',
    description:
      '查看 UE 资源库状态：目标游戏、pak 挂载数、未挂载数、路径条目数、扩展名分布、挂载耗时。'
      + '确认环境或判断某个游戏能不能读时用它。',
    parameters: { type: 'object', properties: { game: GAME_PARAM } },
    render: renderInfo,
    run: (args) => runUecli(['info', ...targetArgs(args)]),
  }))

  add(defineTool({
    name: 'ue_ls',
    description:
      '列出一个 UE 内容目录下的子目录与文件（单层，不递归）。路径是 pak 内部路径，不带开头的 /，例如 '
      + '"NRC/Content/NewRoco/Modules/System/Activity"。留空列根。先 ls 再往里走，比直接 search 更能看清结构。',
    parameters: {
      type: 'object',
      properties: {
        path: { type: 'string', description: '目录路径（pak 内路径，不含首尾斜杠）。留空表示根目录。' },
        ext: { type: 'string', description: '只列某个扩展名的文件，如 ".uasset"、".png"。' },
        limit: { type: 'number', description: '目录与文件各自最多返回多少条，默认 200。' },
        dirsOnly: { type: 'boolean', description: '只要目录，不要文件。' },
        game: GAME_PARAM,
      },
    },
    render: renderList,
    run: (args) => {
      const argv = ['ls']
      if (str(args.path)) argv.push(String(args.path))
      if (str(args.ext)) argv.push('--ext', String(args.ext))
      if (args.limit) argv.push('--limit', String(args.limit))
      if (args.dirsOnly) argv.push('--dirs-only')
      return runUecli([...argv, ...targetArgs(args)])
    },
  }))

  add(defineTool({
    name: 'ue_search',
    description:
      '在全部 pak 路径里按子串搜索资产（不读内容，很快）。适合按名字找资产、确认某个类有多少个变体。'
      + '结果是 pak 内路径，可直接喂给 ue_read / ue_export。',
    parameters: {
      type: 'object',
      properties: {
        pattern: { type: 'string', description: '要匹配的子串（默认不区分大小写）；配 regex:true 时按正则。' },
        ext: { type: 'string', description: '限定扩展名，如 ".uasset"；按类名找请改用 pattern。' },
        limit: { type: 'number', description: '最多返回多少条，默认 50。' },
        regex: { type: 'boolean', description: 'pattern 按正则解释。' },
        game: GAME_PARAM,
      },
      required: ['pattern'],
    },
    render: renderSearch,
    run: (args) => {
      if (!str(args.pattern)) return Promise.resolve({ ok: false, error: 'pattern 必填' })
      const argv = ['search', String(args.pattern)]
      if (str(args.ext)) argv.push('--ext', String(args.ext))
      if (args.limit) argv.push('--limit', String(args.limit))
      if (args.regex) argv.push('--regex')
      return runUecli([...argv, ...targetArgs(args)])
    },
  }))

  add(defineTool({
    name: 'ue_read',
    description:
      '读取单个资产的属性。纹理返回尺寸/像素格式/字节数；材质、蓝图、数据表等返回序列化 JSON'
      + '（默认截断到 20000 字节，要全文用 ue_export format=json）。路径可带或不带 .uasset。',
    parameters: {
      type: 'object',
      properties: {
        path: { type: 'string', description: '资产的 pak 内路径，如 "NRC/Content/.../Ml_WD_PCT_1000073.uasset"。' },
        maxBytes: { type: 'number', description: 'JSON 截断阈值，默认 20000。' },
        game: GAME_PARAM,
      },
      required: ['path'],
    },
    render: renderRead,
    run: (args) => {
      if (!str(args.path)) return Promise.resolve({ ok: false, error: 'path 必填' })
      const argv = ['read', String(args.path)]
      if (args.maxBytes) argv.push('--maxBytes', String(args.maxBytes))
      return runUecli([...argv, ...targetArgs(args)])
    },
  }))

  add(defineTool({
    name: 'ue_export',
    description:
      '把资产导出成文件：纹理 → PNG，其余 → 完整 JSON。返回绝对路径，可直接用 read 看、用 present 交付。',
    parameters: {
      type: 'object',
      properties: {
        path: { type: 'string', description: '资产的 pak 内路径。' },
        format: { type: 'string', enum: ['auto', 'png', 'json'], description: 'auto（默认）按资产类型选；png 只对纹理有意义。' },
        outDir: { type: 'string', description: '输出目录；不填用插件配置的 outDir。' },
        game: GAME_PARAM,
      },
      required: ['path'],
    },
    render: renderExport,
    run: (args) => {
      if (!str(args.path)) return Promise.resolve({ ok: false, error: 'path 必填' })
      const argv = ['export', String(args.path)]
      argv.push('--out', String(str(args.outDir) || settings.outDir))
      if (str(args.format)) argv.push('--format', String(args.format))
      return runUecli([...argv, ...targetArgs(args)])
    },
  }))

  return () => {
    for (const dispose of disposers) {
      try {
        if (typeof dispose === 'function') dispose()
      } catch {
        /* 卸载异常不影响其它插件 */
      }
    }
  }
}

const PROMPT = [
  '本会话装了「UE 资源」插件：可以直接读 Unreal Engine pak 里的资产，不需要打开 FModel。',
  '目标游戏自动从 FModel 配置（%APPDATA%\\FModel\\AppSettings.json）推导；不知道有哪些游戏时先 ue_projects，读写报错时先 ue_doctor。',
  '顺序是 ue_info（确认能挂上）→ ue_ls 摸目录 → ue_search 按名字找 → ue_read 看属性 → ue_export 落盘。',
  '路径用 pak 内路径（形如 NRC/Content/...），不带开头的 /；ue_read 的 path 带不带 .uasset 都行。',
  '每次调用都会重新挂载全部 pak（约 1 秒），所以别拿它当高频循环用；一次要多个结果时调大 limit 而不是连发多次。',
  '纹理用 ue_export 出 PNG（ue_read 只给尺寸元数据），导出后用 read 或 present 交付。',
  '目标游戏不是洛克王国世界时同样可用：传 game 参数（FModel 里的名字片段）或让用户在插件配置里设 paksDir/aesKey/ueVersion。',
].join('\n')

export function apply(ctx, config) {
  applyConfig(config)
  ctx.inject(['tools'], (tctx) => {
    tctx.effect(() => registerTools(tctx), name + ': tools')
  })
  ctx.inject(['systemPrompt'], (sctx) => {
    try {
      sctx.systemPrompt.section({ name, order: 62, text: PROMPT })
    } catch {
      /* 提示词注入失败不影响工具 */
    }
  })
}
