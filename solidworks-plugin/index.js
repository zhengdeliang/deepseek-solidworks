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
  assemblyTemplate: null,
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

const partPathArgs = {
  type: 'object',
  properties: {
    part_path: {
      type: 'string',
      description: '当前工作区里已有的 .SLDPRT 文件路径，例如 reference/实验/曲柄.SLDPRT。',
    },
  },
  required: ['part_path'],
  additionalProperties: false,
};

function clone(value) {
  return JSON.parse(JSON.stringify(value));
}

function componentFileStem(component) {
  const label = String(component.label || component.id)
    .replace(/[<>:"/\\|?*\u0000-\u001F]/g, '_')
    .replace(/[. ]+$/g, '');
  const stem = label || component.id;
  if (/^(con|prn|aux|nul|com[1-9]|lpt[1-9])$/i.test(stem)) return component.id;
  return stem;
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

  function outputPaths(cwd, name, formats, kind = 'part') {
    const targetDir = path.join(cwd, cfg.outputRoot, name);
    if (!inside(cwd, targetDir)) {
      throw new Error('输出目录必须位于当前会话工作区内。');
    }
    const wanted = new Set(formats || []);
    const assembly = kind === 'assembly';
    return {
      targetDir,
      native: path.join(targetDir, `${name}.${assembly ? 'SLDASM' : 'SLDPRT'}`),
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
    description: `准备在 SolidWorks 2021–2023 中新建零件或装配体时使用。先用文件工具把建模方案写成当前工作区里的 JSON 配方，再调用本工具校验并请用户确认；只有用户确认后才会返回 plan_id，后续 sw_build 只能执行这份已确认的配方。建模配方格式和坐标约定必须阅读 ${RECIPE_DOC}。单件配方的 type 缺省或为 part；第三版新增 type 为 assembly 的装配配方，只插入工作区内已有的 .SLDPRT，不新建或修改零件，并按 components/mates 做重合、同轴、距离等基础配合。装配配方可先用 sw_inspect_part 只读检查零件，得到参考平面、圆边和平面候选。零件和装配体名没有特殊要求时默认使用中文，例如「健身车脚踏曲柄」「健身车脚踏曲柄装配」；每个特征、组件和配合必须带 label 作为 SolidWorks 特征树显示名，没有特殊要求时也用中文，内部 id 用英文做引用。第二版的自定义基准面（planes 的 origin、u、v，法向 u×v）继续保留，仍不支持在已有模型面上画草图。不要用英文别名或拼音替代显示名；用户明确指定名称时再按用户的。本工具不启动 SolidWorks、不创建文档。开始前可先用 sw_status 检查环境。`,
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
      const componentPaths = new Map();
      if (normalized.kind === 'assembly') {
        for (const component of normalized.components) {
          const componentPath = resolveInside(cwd, component.file, `组件「${component.label}」的 file`);
          let stat;
          try {
            stat = fs.statSync(componentPath);
          } catch {
            throw new Error(`组件「${component.label}」的零件文件不存在：${component.file}`);
          }
          if (!stat.isFile()) throw new Error(`组件「${component.label}」的 file 不是文件：${component.file}`);
          if (!/\.sldprt$/i.test(componentPath)) throw new Error(`组件「${component.label}」必须是 .SLDPRT 文件：${component.file}`);
          componentPaths.set(component.id, componentPath);
        }
      }
      const paths = outputPaths(cwd, recipe.name, normalized.outputs.formats, normalized.kind);
      const existing = existingOutputs(paths);
      if (existing.length > 0 && !normalized.outputs.overwrite) {
        const names = existing.map(([key, value]) => `${key}: ${path.relative(cwd, value)}`).join('\n');
        throw new Error(`这些输出文件已经存在，而配方没有允许覆盖：\n${names}\n请换一个零件名，或在 outputs 里把 overwrite 设为 true 后重新确认。`);
      }
      const question = {
        id: 'sw_plan_approval',
        header: normalized.kind === 'assembly' ? '确认装配' : '确认建模',
        question: normalized.kind === 'assembly'
          ? `在 SolidWorks 里新建「${recipe.name}」并按这份方案装配吗？`
          : `在 SolidWorks 里新建「${recipe.name}」并按这份方案建模吗？`,
        detail: summary,
        options: [
          {
            label: '批准执行',
            description: normalized.kind === 'assembly'
              ? '只新建这个装配体并执行下面这份装配方案。'
              : '只新建这个零件并执行下面这份方案。',
          },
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
        kind: normalized.kind,
        componentPaths,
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
        kind: normalized.kind,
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
    description: '执行 sw_plan 已获用户批准的那份方案：单件配方新建一个 SolidWorks 零件并逐个添加特征；装配配方新建一个装配体，插入已确认的已有零件，按顺序添加基础配合，然后检查组件数、配合数和包围盒。只执行方案里原样的内容，不会修改已有零件。一个时刻只允许一个建模任务。检查不通过时不会允许导出。',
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
        const kind = plan.normalized.kind;
        let start;
        if (kind === 'assembly') {
          const componentDir = path.join(plan.paths.targetDir, 'components');
          fs.mkdirSync(componentDir, { recursive: true });
          const components = plan.normalized.components.map((component) => {
            const source = plan.componentPaths.get(component.id);
            const destination = path.join(componentDir, `${componentFileStem(component)}.SLDPRT`);
            if (path.resolve(source) !== path.resolve(destination)) {
              fs.copyFileSync(source, destination);
            }
            return { ...component, file: destination };
          });
          start = await helper.request('begin_assembly', {
            buildId,
            assemblyName: plan.recipe.name,
            components,
            mates: plan.normalized.mates,
            assemblyTemplate: cfg.assemblyTemplate,
            checkpointDir,
            stagingDir,
            solidworksExecutable: cfg.solidworksExecutable,
          }, { timeoutMs: 360000 });
          plan.build = { id: buildId, title: start.title, buildDir, kind };
          for (let index = 0; index < plan.normalized.mates.length; index += 1) {
            if (exec.signal?.aborted) throw new Error('装配已被取消。');
            const mate = plan.normalized.mates[index];
            try {
              await helper.request('add_mate', {
                buildId,
                index,
              }, { timeoutMs: 240000 });
            } catch (error) {
              if (error instanceof SolidWorksBridgeError) {
                error.message = `第 ${index + 1} 条配合（${mate.label || mate.id}）失败：${error.message}`;
                error.planId = plan.id;
              }
              throw error;
            }
          }
        } else {
          start = await helper.request('begin_build', {
            buildId,
            partName: plan.recipe.name,
            planes: plan.normalized.planes,
            partTemplate: cfg.partTemplate,
            checkpointDir,
            stagingDir,
            solidworksExecutable: cfg.solidworksExecutable,
          }, { timeoutMs: 360000 });
          plan.build = { id: buildId, title: start.title, buildDir, kind };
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
        if (kind === 'assembly') {
          plan.componentSummary = finish.components;
          plan.mateSummary = finish.mates;
        } else {
          plan.featureSummary = finish.features;
        }
        if (!checksPassed) {
          plan.status = 'check_failed';
          return {
            ok: false,
            plan_id: plan.id,
            part_name: plan.recipe.name,
            kind,
            status: 'check_failed',
            message: kind === 'assembly'
              ? '装配体建出来了，但没有通过方案里的检查。没有保存最终文件。'
              : '零件建出来了，但没有通过方案里的检查。没有保存最终文件。',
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
          kind,
          status: 'built',
          message: kind === 'assembly'
            ? '装配体建模完成并通过检查。可以调用 sw_export 保存和导出。'
            : '零件建模完成并通过检查。可以调用 sw_export 保存和导出。',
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
    description: '只读查看 sw_build 建出的 SolidWorks 零件或装配体：零件返回特征树、特征错误、单位、包围盒、体积、实体数量和草图约束状态；装配体返回组件、配合、配合错误、包围盒和特征树。不会保存或导出文件。',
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

  const inspectPartTool = {
    name: 'sw_inspect_part',
    host: 'independent',
    description: '只读检查当前工作区里已有的 .SLDPRT 零件，返回特征树、参考平面、圆边（直径/中心/轴）和平面面（法向/点/面积）候选，用来编写装配体配方的配合引用。会复制到 .sw-harness 的临时文件再打开，关闭后不修改原零件；不会保存或导出原零件。',
    parameters: partPathArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => false,
    timeoutMs: 180000,
    async execute(args, exec) {
      requireTool(exec, 'sw_inspect_part');
      if (!args || typeof args.part_path !== 'string') throw new Error('part_path 必须是字符串。');
      if (buildLock) throw new Error('有建模任务正在进行；等它结束后再探测零件。');
      const cwd = await cwdOf(exec);
      const partPath = resolveInside(cwd, args.part_path, 'part_path');
      let stat;
      try {
        stat = fs.statSync(partPath);
      } catch {
        throw new Error(`找不到零件文件：${args.part_path}`);
      }
      if (!stat.isFile()) throw new Error(`part_path 不是文件：${args.part_path}`);
      if (!/\.sldprt$/i.test(partPath)) throw new Error(`part_path 必须是 .SLDPRT 零件：${args.part_path}`);
      const inspectDir = path.join(cwd, '.sw-harness', 'inspect');
      fs.mkdirSync(inspectDir, { recursive: true });
      const tempPath = path.join(inspectDir, `${randomId('part')}_${path.basename(partPath)}`);
      fs.copyFileSync(partPath, tempPath);
      try {
        const result = await getBridge().request('inspect_part', {
          partPath: tempPath,
          solidworksExecutable: cfg.solidworksExecutable,
        }, { timeoutMs: 120000 });
        result.path = partPath;
        result.source_path = partPath;
        result.inspected_copy = tempPath;
        return result;
      } finally {
        try { fs.rmSync(tempPath, { force: true }); } catch { /* ignored build area */ }
      }
    },
  };

  const exportTool = {
    name: 'sw_export',
    host: 'independent',
    description: '按 sw_plan 批准且检查通过的输出设置，保存 .SLDPRT 或 .SLDASM、STEP、STL、PDF 预览和 PNG 截图；v3 装配体只导出 .SLDASM、STEP 和 PNG。目标文件已存在且方案不允许覆盖时会被拒绝。成功后会在对话里显示模型截图。',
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
          kind: plan.kind,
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
    description: '只读检查本机是否装了 SolidWorks 2021–2023、它当前是否在运行、能否找到零件/装配体/工程图模板，以及辅助进程是否可用。不会启动 SolidWorks，也不会修改任何文件。准备建模或装配前可以先调用它。',
    parameters: noArgs,
    output: { schema: outputSchema, render: renderValue },
    isConcurrencySafe: () => true,
    timeoutMs: 120000,
    async execute() {
      const result = await getBridge().request('status', {
        solidworksExecutable: cfg.solidworksExecutable,
        partTemplate: cfg.partTemplate,
        drawingTemplate: cfg.drawingTemplate,
        assemblyTemplate: cfg.assemblyTemplate,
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

  const tools = [statusTool, planTool, buildTool, inspectTool, inspectPartTool, exportTool];
  for (const tool of tools) {
    ctx.effect(() => ctx.tools.register(tool));
  }
}

export const name = 'solidworks-harness';
