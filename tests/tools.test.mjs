import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { apply } from '../solidworks-plugin/index.js';

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const platePath = path.join(root, 'solidworks-plugin', 'examples', 'plate.json');

function makePlugin(approve = true, prompt = null) {
  const cwd = fs.mkdtempSync(path.join(os.tmpdir(), 'swh-plugin-test-'));
  fs.mkdirSync(path.join(cwd, 'plans'), { recursive: true });
  fs.writeFileSync(path.join(cwd, 'plans', 'plate.json'), fs.readFileSync(platePath, 'utf8'));
  const tools = new Map();
  let effectCount = 0;
  const ctx = {
    logger: { debug() {}, warn() {} },
    effect(fn) {
      effectCount += 1;
      const dispose = fn();
      return typeof dispose === 'function' ? dispose : () => {};
    },
    tools: {
      register(tool) {
        tools.set(tool.name, tool);
        return () => tools.delete(tool.name);
      },
    },
    userQuestions: {
      async ask(request) {
        if (prompt) prompt(request);
        const q = request.questions[0];
        return {
          answers: [{
            id: q.id,
            selected: [approve ? '批准执行' : '不批准'],
          }],
        };
      },
    },
    workingDirectory: {
      async ensure() { return cwd; },
    },
    get() { return undefined; },
  };
  apply(ctx, { outputRoot: 'models', solidworksExecutable: 'C:\\does-not-exist\\SLDWORKS.exe' });
  return { cwd, tools, ctx, effectCount };
}

function writeAssemblyFixture(cwd, overrides = {}) {
  const partsDir = path.join(cwd, 'reference', '实验');
  fs.mkdirSync(partsDir, { recursive: true });
  for (const name of ['曲柄.SLDPRT', '滚筒.SLDPRT', '脚踏.SLDPRT']) {
    fs.writeFileSync(path.join(partsDir, name), 'fixture');
  }
  const recipe = {
    schema: 1,
    type: 'assembly',
    name: '测试装配',
    units: 'mm',
    summary: '装配测试',
    components: [
      { id: 'crank', label: '曲柄体', file: 'reference/实验/曲柄.SLDPRT', fixed: true },
      { id: 'sleeve', label: '滚珠套管', file: 'reference/实验/滚筒.SLDPRT' },
      { id: 'pedal', label: '脚踏轴', file: 'reference/实验/脚踏.SLDPRT' },
    ],
    mates: [
      {
        id: 'pedal_bore',
        label: '脚踏轴入曲柄孔',
        type: 'concentric',
        refs: [
          { component: 'pedal', cylindricalFace: { diameter: 14, center: [0, 0, 0], area: 879.6459 } },
          { component: 'crank', cylindricalFace: { diameter: 14, center: [140, 0, 20], area: 879.6459 } },
        ],
      },
    ],
    checks: { componentCount: 3, mateCount: 1 },
    outputs: { formats: ['step'], overwrite: false },
    ...overrides,
  };
  fs.writeFileSync(path.join(cwd, 'plans', 'assembly.json'), JSON.stringify(recipe, null, 2));
  return 'plans/assembly.json';
}

const exec = {
  agent: { id: 'root-agent' },
  signal: new AbortController().signal,
};

test('registers the six tools and their descriptions', () => {
  const { tools, effectCount } = makePlugin();
  assert.deepEqual([...tools.keys()], ['sw_status', 'sw_plan', 'sw_build', 'sw_inspect', 'sw_inspect_part', 'sw_export']);
  assert.match(tools.get('sw_plan').description, /RECIPE\.md/);
  assert.match(tools.get('sw_plan').description, /assembly/);
  assert.match(tools.get('sw_inspect_part').description, /圆边/);
  assert.equal(tools.get('sw_inspect_part').parameters.required[0], 'part_path');
  assert.equal(tools.get('sw_plan').parameters.required[0], 'recipe_path');
  assert.equal(typeof tools.get('sw_plan').output.render, 'function');
  assert.ok(effectCount >= 6);
});

test('approval is bound to the exact recipe and returns a plan id', async () => {
  let seen;
  const { tools } = makePlugin(true, (request) => { seen = request; });
  const result = await tools.get('sw_plan').execute({ recipe_path: 'plans/plate.json' }, exec);
  assert.equal(result.approved, true);
  assert.match(result.plan_id, /^swp_[0-9a-f]{12}$/);
  assert.equal(seen.questions.length, 1);
  assert.equal(seen.questions[0].intent.kind, 'approval');
  assert.equal(seen.questions[0].intent.approve, '批准执行');
  assert.equal(seen.questions[0].options.length, 2);
  assert.match(seen.questions[0].detail, /建模步骤/);
});

test('a rejected plan creates no usable plan id', async () => {
  const { tools } = makePlugin(false);
  const result = await tools.get('sw_plan').execute({ recipe_path: 'plans/plate.json' }, exec);
  assert.equal(result.approved, false);
  assert.equal(result.plan_id, null);
  assert.match(result.note, /没有批准/);
});

test('existing targets block a non-overwriting plan before asking', async () => {
  let asked = false;
  const setup = makePlugin(true, () => { asked = true; });
  fs.mkdirSync(path.join(setup.cwd, 'models', '底板_100x60'), { recursive: true });
  fs.writeFileSync(path.join(setup.cwd, 'models', '底板_100x60', '底板_100x60.SLDPRT'), 'x');
  await assert.rejects(
    () => setup.tools.get('sw_plan').execute({ recipe_path: 'plans/plate.json' }, exec),
    /已经存在/,
  );
  assert.equal(asked, false);
});

test('the plan tool refuses paths outside the session workspace', async () => {
  const { tools } = makePlugin();
  await assert.rejects(
    () => tools.get('sw_plan').execute({ recipe_path: '..\\outside.json' }, exec),
    /工作区内/,
  );
});

test('an approved-but-unbuilt plan cannot be inspected or exported', async () => {
  const { tools } = makePlugin(true);
  const result = await tools.get('sw_plan').execute({ recipe_path: 'plans/plate.json' }, exec);
  await assert.rejects(
    () => tools.get('sw_inspect').execute({ plan_id: result.plan_id }, exec),
    /还没有建出/,
  );
  await assert.rejects(
    () => tools.get('sw_export').execute({ plan_id: result.plan_id }, exec),
    /当前状态/,
  );
});

test('a plan id is tied to the approving agent', async () => {
  const { tools } = makePlugin(true);
  const result = await tools.get('sw_plan').execute({ recipe_path: 'plans/plate.json' }, exec);
  const other = { ...exec, agent: { id: 'another-agent' } };
  await assert.rejects(
    () => tools.get('sw_export').execute({ plan_id: result.plan_id }, other),
    /不属于当前会话/,
  );
});

test('an assembly recipe is planned as a new SLDASM with component files checked', async () => {
  const setup = makePlugin(true);
  const recipePath = writeAssemblyFixture(setup.cwd);
  const result = await setup.tools.get('sw_plan').execute({ recipe_path: recipePath }, exec);
  assert.equal(result.approved, true);
  assert.equal(result.kind, 'assembly');
  assert.match(result.target_dir, /测试装配/);
  assert.match(result.summary, /装配组件/);
  assert.match(result.summary, /圆柱面/);
  assert.match(result.summary, /SLDASM/);
});

test('an assembly plan rejects missing component files and outside-workspace parts', async () => {
  const setup = makePlugin(true);
  const recipePath = writeAssemblyFixture(setup.cwd, {
    components: [
      { id: 'crank', label: '曲柄体', file: 'reference/实验/不存在.SLDPRT', fixed: true },
    ],
    mates: [],
    checks: { componentCount: 1 },
  });
  await assert.rejects(
    () => setup.tools.get('sw_plan').execute({ recipe_path: recipePath }, exec),
    /不存在/,
  );
  await assert.rejects(
    () => setup.tools.get('sw_inspect_part').execute({ part_path: '..\\outside.SLDPRT' }, exec),
    /工作区内/,
  );
});
