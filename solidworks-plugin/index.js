import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {
  SolidWorksBridge,
  SolidWorksBridgeError,
  packageRoot,
} from './lib/bridge.js';
import {
  RecipeError,
  evaluateChecks,
  parseRecipeText,
} from './lib/recipe.js';

const RECIPE_DOC = path.join(packageRoot, 'docs', 'RECIPE.md');
const DEFAULTS = {
  outputRoot: 'models',
  solidworksExecutable: null,
  partTemplate: null,
  drawingTemplate: null,
};

export const inject = ['tools', 'userQuestions', 'workingDirectory'];

function randomId(prefix) {
  return `${prefix}_${crypto.randomBytes(6).toString('hex')}`;
}

function textResult(value) {
  return { type: 'text', text: JSON.stringify(value, null, 2) };
}

function renderValue(_args, value) {
  const blocks = [textResult(value)];
  if (value && value.image) {
    blocks.push({ type: 'image', attachment: value.image });
  }
  return blocks;
}

const outputSchema = {
  type: 'object',
  properties: {
    image: { type: 'object', additionalProperties: true },
  },
  additionalProperties: true,
};

const noArgs = {
  type: 'object',
  properties: {},
  additionalProperties: false,
};

const planArgs = {
  type: 'object',
  properties: {
    recipe_path: {
      type: 'string',
      description: '当前工作区里的建模配方 JSON 文件路径，例如 plans/plate.json。格式见 docs/RECIPE.md。',
    },
  },
  required: ['recipe_path'],
  additionalProperties: false,
};

const planIdArgs = {
  type: 'object',
  properties: {
    plan_id: {
      type: 'string',
      description: 'sw_plan 在用户批准方案后返回的 plan_id。',
    },
  },
  required: ['plan_id'],
  additionalProperties: false,
};

function clone(value) {
  return JSON.parse(JSON.stringify(value));
}

export function apply(ctx, config = {}) {
  const cfg = { ...DEFAULTS, ...(config || {}) };
  if (typeof cfg.outputRoot !== 'string' || path.isAbsolute(cfg.outputRoot) ||
      path.normalize(cfg.outputRoot).startsWith('..')) {
    throw new Error('SolidWorks 插件配置 outputRoot 必须是工作区内的相对目录');
  }
  const logger = {
    debug(message) {
      if (message === undefined || message === null) return;
      try { ctx.logger?.debug?.(String(message)); } catch { }
    },
    warn(message) {
      try { ctx.logger?.warn?.(String(message)); } catch { }
    },
  };
  let bridge = null;
  let buildLock = false;
  const plans = new Map();

  function getBridge() {
    if (!bridge) {
      bridge = new SolidWorksBridge({
        executable: cfg.solidworksExecutable,
        logger,
      });
    }
    return bridge;
  }

  ctx.effect(() => () => {
    if (bridge) bridge.close();
  });

  async function cwdOf(exec) {
    if (!exec.agent) throw new Error('需要在一个有工作目录的会话里使用 SolidWorks 工具。');
    const cwd = await ctx.workingDirectory.ensure(exec.agent, exec.signal);
    if (!cwd) throw new Error('当前会话没有工作目录。');
    return path.resolve(cwd);
  }

  function inside(root, target) {
    const relative = path.relative(root, target);
    return relative !== '' && !relative.startsWith('..') && !path.isAbsolute(relative);
  }

  function resolveInside(cwd, value, what) {
    if (typeof value !== 'string' || value.trim() === '') {
      throw new Error(`${what} 不能为空。`);
    }
    const resolved = path.resolve(cwd, value);
    if (!inside(cwd, resolved)) throw new Error(`${what} 必须位于当前会话工作区内。`);
    return resolved;
  }

  function outputPaths(cwd, name, formats) {
    const targetDir = path.join(cwd, cfg.outputRoot, name);
    if (!inside(cwd, targetDir)) {
      throw new Error('输出目录必须位于当前会话工作区内。');
    }
    const wanted = new Set(formats || []);
    return {
      targetDir,
      native: path.join(targetDir, `${name}.SLDPRT`),
      step: wanted.has('step') ? path.join(targetDir, `${name}.step`) : null,
      stl: wanted.has('stl') ? path.join(targetDir, `${name}.stl`) : null,
      pdf: wanted.has('pdf') ? path.join(targetDir, `${name}.pdf`) : null,
      png: path.join(targetDir, `${name}.png`),
    };
  }

  function existingOutputs(paths) {
    return Object.entries(paths)
      .filter(([key]) => key !== 'targetDir')
      .filter(([, value]) => typeof value === 'string' && fs.existsSync(value));
  }

  function agentCheck(plan, exec) {
    if (!exec.agent || exec.agent.id !== plan.agentId) {
      throw new Error('这个方案号不属于当前会话，不能使用。');
    }
  }

  function getPlan(planId, exec) {
    if (typeof planId !== 'string' || !planId) throw new Error('缺少 plan_id。');
    const plan = plans.get(planId);
    if (!plan) throw new Error('找不到这个方案号；可能会话或插件已重启。请重新生成方案。');
    agentCheck(plan, exec);
    return plan;
  }

  function requireTool(exec, name) {
    if (!exec || !exec.agent) throw new Error(`${name} 需要一个主会话里的用户。`);
  }

  const planTool = {
    name: 'sw_plan',
    host: 'independent',
    description: `准备在 SolidWorks 2021–2023 中新建零件时使用。先用文件工具把建模方案写成当前工作区里的 JSON 配方，再调用本工具校验并请用户确认；只有用户确认后才会返回 plan_id，后续 sw_build 只能执行这份已确认的配方。建模配方格式和坐标约定必须阅读 ${RECIPE_DOC}。零件名没有特殊要求时默认使用中文，例如「健身车脚踏曲柄」「底板_100x60」；每个特征必须带 label 作为 SolidWorks 特征树显示名，没有特殊要求时也用中文，例如「左端凸台」「中心通孔」，内部 id 用英文做引用。第二版支持用顶层 planes 定义自定义基准面（origin、u、v，法向 u×v），在面上做拉伸、切除、孔和旋转，可用来建斜支管和斜面上的法兰；仍然不做模型面拾取和装配。不要用英文别名或拼音替代显示名；用户明确指定名称时再按用户的。本工具不启动 SolidWorks、不创建文档。开始前可先用 sw_status 检查环境。`,
    parameters: planArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => false,
    async execute(args, exec) {
      requireTool(exec, 'sw_plan');
      if (!args || typeof args.recipe_path !== 'string') throw new Error('recipe_path 必须是字符串。');
      const cwd = await cwdOf(exec);
      const recipePath = resolveInside(cwd, args.recipe_path, 'recipe_path');
      let text;
      try {
        const stat = fs.statSync(recipePath);
        if (!stat.isFile()) throw new Error('不是文件');
        if (stat.size > 1024 * 1024) throw new Error('配方文件超过 1 MB');
        text = fs.readFileSync(recipePath, 'utf8');
      } catch (error) {
        throw new Error(`读不到建模配方 ${args.recipe_path}：${error.message}`);
      }
      let parsed;
      try {
        parsed = parseRecipeText(text, { rawText: text, outputRoot: cfg.outputRoot });
      } catch (error) {
        if (error instanceof RecipeError) throw error;
        throw new Error(`配方处理失败：${error.message}`);
      }
      const { recipe, normalized, summary, recipeHash } = parsed;
      const paths = outputPaths(cwd, recipe.name, normalized.outputs.formats);
      const existing = existingOutputs(paths);
      if (existing.length > 0 && !normalized.outputs.overwrite) {
        const names = existing.map(([key, value]) => `${key}: ${path.relative(cwd, value)}`).join('\n');
        throw new Error(`这些输出文件已经存在，而配方没有允许覆盖：\n${names}\n请换一个零件名，或在 outputs 里把 overwrite 设为 true 后重新确认。`);
      }
      const question = {
        id: 'sw_plan_approval',
        header: '确认建模',
        question: `在 SolidWorks 里新建「${recipe.name}」并按这份方案建模吗？`,
        detail: summary,
        options: [
          { label: '批准执行', description: '只新建这个零件并执行下面这份方案。' },
          { label: '不批准', description: '不创建或修改任何 SolidWorks 文档。' },
        ],
        intent: {
          kind: 'approval',
          approve: '批准执行',
          reject: '不批准',
        },
      };
      let answer;
      try {
        answer = await ctx.userQuestions.ask({
          questions: [question],
          agent: exec.agent,
          signal: exec.signal,
        });
      } catch (error) {
        throw new Error(`需要用户确认建模方案，但无法向用户提问：${error.message}`);
      }
      const item = Array.isArray(answer?.answers)
        ? answer.answers.find((candidate) => candidate.id === question.id)
        : undefined;
      const selected = Array.isArray(item?.selected) ? item.selected : [];
      const note = typeof item?.custom === 'string' && item.custom.trim()
        ? item.custom.trim()
        : undefined;
      if (!selected.includes('批准执行')) {
        return {
          approved: false,
          plan_id: null,
          part_name: recipe.name,
          note: note || '用户没有批准这份方案。',
        };
      }
      const planId = randomId('swp');
      const now = new Date().toISOString();
      const plan = {
        id: planId,
        agentId: exec.agent.id,
        cwd,
        recipePath,
        recipe,
        normalized,
        summary,
        recipeHash,
        paths,
        status: 'approved',
        createdAt: now,
        approvedAt: now,
        builtAt: null,
        build: null,
        checks: null,
        checksPassed: null,
        metrics: null,
        lastCheckpoint: null,
        error: null,
        exportAttempted: false,
        exportedFiles: {},
        exportErrors: [],
        image: null,
      };
      plans.set(planId, plan);
      return {
        approved: true,
        plan_id: planId,
        part_name: recipe.name,
        recipe_hash: recipeHash,
        recipe_path: path.relative(cwd, recipePath),
        target_dir: path.relative(cwd, paths.targetDir),
        summary,
        note,
        next: '用户已确认。现在调用 sw_build，plan_id 同上。',
      };
    },
  };

  const buildTool = {
    name: 'sw_build',
    host: 'independent',
    description: '执行 sw_plan 已获用户批准的那份方案：新建一个 SolidWorks 零件，逐个添加特征，建完后自动检查实体数、包围盒和体积。只执行方案里原样的特征，不会修改已有文档。一个时刻只允许一个建模任务。检查不通过时不会允许导出。',
    parameters: planIdArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => false,
    timeoutMs: 1800000,
    async execute(args, exec) {
      requireTool(exec, 'sw_build');
      const plan = getPlan(args?.plan_id, exec);
      if (plan.status !== 'approved') {
        throw new Error(`这个方案当前状态是 ${plan.status}，不能再次建模；需要改方案时请重新生成并确认。`);
      }
      if (buildLock) throw new Error('另一个建模任务正在进行。等它结束后再试。');
      buildLock = true;
      plan.status = 'building';
      const buildId = plan.id;
      const buildDir = path.join(plan.cwd, '.sw-harness', 'builds', buildId);
      const checkpointDir = path.join(buildDir, 'checkpoints');
      const stagingDir = path.join(buildDir, 'staging');
      fs.mkdirSync(checkpointDir, { recursive: true });
      fs.mkdirSync(stagingDir, { recursive: true });
      fs.mkdirSync(plan.paths.targetDir, { recursive: true });
      const helper = getBridge();
      try {
        const start = await helper.request('begin_build', {
          buildId,
          partName: plan.recipe.name,
          planes: plan.normalized.planes,
          partTemplate: cfg.partTemplate,
          checkpointDir,
          stagingDir,
          solidworksExecutable: cfg.solidworksExecutable,
        }, { timeoutMs: 360000 });
        plan.build = { id: buildId, title: start.title, buildDir };
        for (let index = 0; index < plan.normalized.features.length; index += 1) {
          if (exec.signal?.aborted) throw new Error('建模已被取消。');
          const feature = plan.normalized.features[index];
          try {
            await helper.request('add_feature', {
              buildId,
              feature,
              index,
            }, { timeoutMs: 240000 });
          } catch (error) {
            if (error instanceof SolidWorksBridgeError) {
              error.message = `第 ${index + 1} 步（${feature.label || feature.id}）失败：${error.message}`;
              error.planId = plan.id;
            }
            throw error;
          }
        }
        const finish = await helper.request('finish_build', { buildId }, { timeoutMs: 120000 });
        const checks = evaluateChecks(plan.normalized, finish.metrics);
        const checksPassed = checks.every((check) => check.pass);
        plan.metrics = finish.metrics;
        plan.checks = checks;
        plan.checksPassed = checksPassed;
        plan.lastCheckpoint = finish.lastCheckpoint || null;
        plan.builtAt = new Date().toISOString();
        plan.build.title = finish.title || plan.build.title;
        plan.featureSummary = finish.features;
        if (!checksPassed) {
          plan.status = 'check_failed';
          return {
            ok: false,
            plan_id: plan.id,
            part_name: plan.recipe.name,
            status: 'check_failed',
            message: '零件建出来了，但没有通过方案里的检查。没有保存最终文件。',
            metrics: finish.metrics,
            checks,
            last_checkpoint: plan.lastCheckpoint,
            next: '查看检查结果并告诉用户；需要改方案或改检查项时重新生成并确认。',
          };
        }
        plan.status = 'built';
        return {
          ok: true,
          plan_id: plan.id,
          part_name: plan.recipe.name,
          status: 'built',
          message: '零件建模完成并通过检查。可以调用 sw_export 保存和导出。',
          metrics: finish.metrics,
          checks,
          last_checkpoint: plan.lastCheckpoint,
          build_dir: path.relative(plan.cwd, buildDir),
        };
      } catch (error) {
        plan.status = 'failed';
        plan.error = {
          message: error.message,
          code: error.code,
          step: error.step,
        };
        throw error;
      } finally {
        buildLock = false;
      }
    },
  };

  const inspectTool = {
    name: 'sw_inspect',
    host: 'independent',
    description: '只读查看 sw_build 建出的 SolidWorks 零件：特征树、特征错误、单位、包围盒、体积、实体数量和草图约束状态。不会保存或导出文件。',
    parameters: planIdArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => false,
    timeoutMs: 180000,
    async execute(args, exec) {
      requireTool(exec, 'sw_inspect');
      const plan = getPlan(args?.plan_id, exec);
      if (plan.status === 'approved' || plan.status === 'building' || !plan.build) {
        throw new Error('这个方案还没有建出可查看的零件。');
      }
      const result = await getBridge().request('inspect', { buildId: plan.id }, { timeoutMs: 60000 });
      if (result.tree && result.tree.length > 120) {
        result.tree = result.tree.slice(0, 120);
        result.tree_truncated = true;
      }
      return result;
    },
  };

  const exportTool = {
    name: 'sw_export',
    host: 'independent',
    description: '按 sw_plan 批准且检查通过的输出设置，保存 .SLDPRT、STEP、STL、PDF 预览和 PNG 截图。目标文件已存在且方案不允许覆盖时会被拒绝。成功后会在对话里显示模型截图。',
    parameters: planIdArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => false,
    timeoutMs: 600000,
    async execute(args, exec) {
      requireTool(exec, 'sw_export');
      const plan = getPlan(args?.plan_id, exec);
      if (plan.status !== 'built' && plan.status !== 'partial' && plan.status !== 'exported') {
        throw new Error(`这个方案当前状态是 ${plan.status}，只有检查和导出都准备好后才能导出。`);
      }
      if (buildLock) throw new Error('有建模任务正在进行；等它结束后再导出。');
      if (plan.exporting) throw new Error('这个方案正在导出。');
      const paths = plan.paths;
      const existing = existingOutputs(paths);
      const retry = plan.exportAttempted;
      if (!retry && existing.length > 0 && !plan.recipe.outputs.overwrite) {
        const names = existing.map(([key, value]) => `${key}: ${path.relative(plan.cwd, value)}`).join('\n');
        throw new Error(`这些输出文件已经存在，而方案没有允许覆盖：\n${names}`);
      }
      plan.exporting = true;
      plan.exportAttempted = true;
      try {
        const result = await getBridge().request('export', {
          buildId: plan.id,
          partPath: paths.native,
          stepPath: paths.step,
          stlPath: paths.stl,
          pdfPath: paths.pdf,
          pngPath: paths.png,
          drawingTemplate: cfg.drawingTemplate,
          stagingDir: plan.build.buildDir ? path.join(plan.build.buildDir, 'staging') : plan.build.buildDir,
          overwrite: Boolean(plan.recipe.outputs.overwrite || retry),
        }, { timeoutMs: 300000 });
        const files = Array.isArray(result.files) ? result.files : [];
        const errors = Array.isArray(result.errors) ? result.errors : [];
        const exported = {};
        for (const file of files) exported[file.format] = file.path;
        plan.exportedFiles = exported;
        plan.exportErrors = errors;
        if (errors.length > 0) {
          plan.status = files.length > 0 ? 'partial' : 'export_failed';
        } else {
          plan.status = 'exported';
        }
        let image = null;
        if (paths.png && fs.existsSync(paths.png)) {
          try {
            const attachments = ctx.get?.('attachments');
            if (attachments) {
              const refs = await attachments.saveImages([{
                data: fs.readFileSync(paths.png),
                mediaType: 'image/png',
                name: `${plan.recipe.name}.png`,
              }]);
              if (refs && refs[0]) image = refs[0];
            }
          } catch (error) {
            logger.warn(`截图保存为对话附件失败：${error.message}`);
          }
        }
        plan.image = image;
        return {
          ok: errors.length === 0,
          plan_id: plan.id,
          part_name: plan.recipe.name,
          status: plan.status,
          message: errors.length === 0
            ? '文件已保存并导出。'
            : '部分输出失败；成功的文件已经写入，失败项列在 errors 里，可以处理后用同一个 plan_id 重试。',
          files,
          errors,
          image,
        };
      } finally {
        plan.exporting = false;
      }
    },
  };

  const statusTool = {
    name: 'sw_status',
    host: 'independent',
    description: '只读检查本机是否装了 SolidWorks 2021–2023、它当前是否在运行、能否找到零件和工程图模板，以及辅助进程是否可用。不会启动 SolidWorks，也不会修改任何文件。准备建模前可以先调用它。',
    parameters: noArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => true,
    timeoutMs: 120000,
    async execute() {
      const result = await getBridge().request('status', {
        solidworksExecutable: cfg.solidworksExecutable,
        partTemplate: cfg.partTemplate,
        drawingTemplate: cfg.drawingTemplate,
      }, { timeoutMs: 60000 });
      return {
        ...result,
        helper_compiled: true,
        plugin_root: packageRoot,
        recipe_doc: RECIPE_DOC,
        tool_note: result.supportedVersion
          ? 'SolidWorks 版本在支持范围内。'
          : 'SolidWorks 版本不在 2021–2023 范围内，仍然可以尝试，但接口兼容性不能保证。',
      };
    },
  };

  const tools = [statusTool, planTool, buildTool, inspectTool, exportTool];
  for (const tool of tools) {
    ctx.effect(() => ctx.tools.register(tool));
  }
}

export const name = 'solidworks-harness';
