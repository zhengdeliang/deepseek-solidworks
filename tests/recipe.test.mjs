import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  RecipeError,
  evaluateChecks,
  parseRecipeText,
} from '../solidworks-plugin/lib/recipe.js';

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const platePath = path.join(root, 'solidworks-plugin', 'examples', 'plate.json');

function plateText() {
  return fs.readFileSync(platePath, 'utf8');
}

function plateObject() {
  return JSON.parse(plateText());
}

function assemblyObject() {
  return {
    schema: 1,
    type: 'assembly',
    name: '测试装配',
    units: 'mm',
    summary: '把已有零件装起来',
    assumptions: ['测试'],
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
      {
        id: 'pedal_seat',
        label: '脚踏轴台肩坐落',
        type: 'coincident',
        align: 'antialigned',
        refs: [
          { component: 'pedal', face: { normal: [0, -1, 0], point: [7, 20, 0], area: 160.2212 } },
          { component: 'crank', face: { normal: [0, 0, 1], point: [140, 0, 20], area: 552.9203 } },
        ],
      },
    ],
    checks: { componentCount: 3, mateCount: 2 },
    outputs: { formats: ['step'], overwrite: false },
  };
}

function assemblyRejects(mutator, fragment) {
  const recipe = assemblyObject();
  mutator(recipe);
  assert.throws(
    () => parseRecipeText(JSON.stringify(recipe)),
    (error) => error instanceof RecipeError && error.message.includes(fragment),
  );
}

function rejectsWith(mutator, fragment) {
  const recipe = plateObject();
  mutator(recipe);
  assert.throws(
    () => parseRecipeText(JSON.stringify(recipe)),
    (error) => error instanceof RecipeError && error.message.includes(fragment),
  );
}

test('sample plate parses and produces a readable plan', () => {
  const parsed = parseRecipeText(plateText(), { rawText: plateText() });
  assert.equal(parsed.recipe.name, '底板_100x60');
  assert.equal(parsed.normalized.features.length, 3);
  assert.equal(parsed.normalized.features[0].label, '基板');
  assert.equal(parsed.normalized.features[0].depth, 10);
  assert.equal(parsed.normalized.features[1].diameter, 20);
  assert.equal(parsed.normalized.features[2].radius, 5);
  assert.match(parsed.summary, /拉伸凸台/);
  assert.match(parsed.summary, /基板/);
  assert.match(parsed.summary, /Ø20 通孔/);
  assert.match(parsed.summary, /R5 圆角/);
  assert.match(parsed.summary, /体积约 56643.81/);
  assert.equal(parsed.recipeHash.length, 64);
});

test('rejects unknown top-level and feature fields', () => {
  rejectsWith((r) => { r.extra = 1; }, '不支持的字段');
  rejectsWith((r) => { r.features[0].surprise = true; }, '不支持的字段');
});

test('requires a safe name and mm units', () => {
  rejectsWith((r) => { r.name = 'a/b'; }, 'name');
  rejectsWith((r) => { r.name = '底板:100'; }, 'name');
  rejectsWith((r) => { r.name = 'CON'; }, 'name');
  rejectsWith((r) => { r.name = 42; }, 'name');
  rejectsWith((r) => { r.units = 'inch'; }, 'mm');
});

test('Chinese display names with common Chinese punctuation are accepted', () => {
  const recipe = plateObject();
  recipe.name = '健身车脚踏曲柄（单件近似）';
  const parsed = parseRecipeText(JSON.stringify(recipe));
  assert.equal(parsed.recipe.name, '健身车脚踏曲柄（单件近似）');
  assert.equal(parsed.normalized.name, '健身车脚踏曲柄（单件近似）');
});

test('every feature needs a unique Chinese-friendly label', () => {
  rejectsWith((r) => { delete r.features[0].label; }, '必须给 SolidWorks 特征树显示名 label');
  rejectsWith((r) => { r.features[1].label = r.features[0].label; }, '重复');
  const recipe = plateObject();
  recipe.features[0].label = '左端凸台（近似）';
  const parsed = parseRecipeText(JSON.stringify(recipe));
  assert.equal(parsed.normalized.features[0].label, '左端凸台（近似）');
  assert.match(parsed.summary, /左端凸台（近似）/);
});

test('custom datum planes validate and features can reference them', () => {
  const recipe = plateObject();
  recipe.planes = [{
    id: 'tilt',
    label: '测试斜面',
    origin: [0, 0, 0],
    u: [1, 0, 0],
    v: [0, 0, 1],
  }];
  recipe.features[0].plane = { datum: 'tilt' };
  const parsed = parseRecipeText(JSON.stringify(recipe));
  assert.equal(parsed.normalized.planes.length, 1);
  assert.equal(parsed.normalized.planes[0].label, '测试斜面');
  assert.match(parsed.summary, /自定义基准面/);
  assert.match(parsed.summary, /测试斜面/);
  assert.match(parsed.summary, /法向 u×v/);
});

test('custom datum planes reject missing, duplicate and degenerate definitions', () => {
  rejectsWith((r) => { r.features[0].plane = { datum: 'missing' }; }, '必须引用顶层 planes');
  rejectsWith((r) => {
    r.planes = [{ id: 'tilt', label: '测试斜面', origin: [0, 0, 0], u: [1, 0, 0], v: [0, 0, 1] }];
    delete r.planes[0].label;
  }, '中文显示名 label');
  rejectsWith((r) => {
    r.planes = [
      { id: 'a', label: '测试面一', origin: [0, 0, 0], u: [1, 0, 0], v: [0, 0, 1] },
      { id: 'b', label: '测试面一', origin: [0, 0, 0], u: [1, 0, 0], v: [0, 1, 0] },
    ];
  }, '重复');
  rejectsWith((r) => {
    r.planes = [{ id: 'tilt', label: '测试斜面', origin: [0, 0, 0], u: [2, 0, 0], v: [0, 0, 1] }];
  }, '单位向量');
  rejectsWith((r) => {
    r.planes = [{ id: 'tilt', label: '测试斜面', origin: [0, 0, 0], u: [1, 0, 0], v: [1, 0, 0] }];
  }, '正交');
  rejectsWith((r) => {
    r.planes = [{ id: 'base', label: '测试斜面', origin: [0, 0, 0], u: [1, 0, 0], v: [0, 0, 1] }];
  }, '重名');
  rejectsWith((r) => {
    r.planes = [{ id: 'tilt', label: '基板', origin: [0, 0, 0], u: [1, 0, 0], v: [0, 0, 1] }];
  }, '重复');
});

test('inclined datum plane example parses', () => {
  const examplePath = path.join(root, 'solidworks-plugin', 'examples', 'inclined_boss.json');
  const parsed = parseRecipeText(fs.readFileSync(examplePath, 'utf8'));
  assert.equal(parsed.normalized.planes.length, 1);
  assert.equal(parsed.normalized.planes[0].label, '45度测试面');
  assert.deepEqual(parsed.normalized.features[1].plane, { datum: 'tilt45' });
  assert.match(parsed.summary, /自定义基准面/);
});

test('rejects unresolved or numeric bad parameters', () => {
  rejectsWith((r) => { r.parameters.width = '100'; }, 'parameters.width');
  rejectsWith((r) => { r.features[0].profile.width = '$missing'; }, '不存在的参数');
  rejectsWith((r) => { r.parameters.width = 0; }, '必须大于 0');
});

test('rejects duplicate ids and forward references', () => {
  rejectsWith((r) => { r.features[1].id = 'base'; }, '重复');
  rejectsWith((r) => {
    r.features[1].kind = 'pattern_linear';
    r.features[1].features = ['does_not_exist'];
    r.features[1].direction = 'X';
    r.features[1].count = 2;
    r.features[1].spacing = 10;
  }, '不存在或不在前面');
});

test('validates holes, roots, edges and checks', () => {
  rejectsWith((r) => { delete r.features[1].through; delete r.features[1].depth; }, '盲孔必须给 depth');
  rejectsWith((r) => { r.features[2].edges = { feature: 'base' }; }, '至少指定 direction');
  rejectsWith((r) => { r.features[2].edges = { feature: 'base', direction: 'Y', circular: true }; }, '只能选一种');
  rejectsWith((r) => { r.checks = {}; }, '至少给 bodyCount');
  rejectsWith((r) => { r.checks.bbox.min = [60, 0, -30]; }, 'min 不能大于 max');
  rejectsWith((r) => { r.outputs.formats = ['step', 'svg']; }, '不支持格式');
});

test('validates closed segment profiles and angle ranges', () => {
  const recipe = plateObject();
  recipe.features = [{
    id: 'base',
    label: '基板',
    kind: 'extrude',
    operation: 'boss',
    plane: { base: 'Front', offset: 0 },
    profile: {
      type: 'segments',
      items: [
        { type: 'line', from: [0, 0], to: [10, 0] },
        { type: 'line', from: [10, 0], to: [10, 10] },
      ],
    },
    depth: 5,
  }];
  recipe.checks = { bodyCount: 1 };
  assert.throws(
    () => parseRecipeText(JSON.stringify(recipe)),
    (error) => error instanceof RecipeError && error.message.includes('没有闭合'),
  );
  const revolve = plateObject();
  revolve.features = [{
    id: 'shaft',
    label: '轴体',
    kind: 'revolve',
    operation: 'boss',
    plane: { base: 'Front', offset: 0 },
    profile: { type: 'rectangle', center: [20, 20], width: 20, height: 30 },
    axis: { direction: 'v', position: 0 },
    angle: 400,
  }];
  revolve.checks = { bodyCount: 1 };
  assert.throws(
    () => parseRecipeText(JSON.stringify(revolve)),
    (error) => error instanceof RecipeError && error.message.includes('360'),
  );
});

test('evaluateChecks reports exact passes and failures', () => {
  const parsed = parseRecipeText(plateText());
  const good = {
    bodyCount: 1,
    bbox: { min: [-50, 0, -30], max: [50, 10, 30] },
    volume: 56643.81,
  };
  assert.equal(evaluateChecks(parsed.normalized, good).every((item) => item.pass), true);
  const bad = {
    bodyCount: 2,
    bbox: { min: [-50, 0, -30], max: [50, 11, 30] },
    volume: 60000,
  };
  const results = evaluateChecks(parsed.normalized, bad);
  assert.equal(results.find((item) => item.name === 'bodyCount').pass, false);
  assert.equal(results.find((item) => item.name === 'bbox').pass, false);
  assert.equal(results.find((item) => item.name === 'volume').pass, false);
});

test('assembly recipe parses with components, mates and assembly checks', () => {
  const parsed = parseRecipeText(JSON.stringify(assemblyObject()));
  assert.equal(parsed.recipe.kind, 'assembly');
  assert.equal(parsed.normalized.kind, 'assembly');
  assert.equal(parsed.normalized.components.length, 3);
  assert.equal(parsed.normalized.mates.length, 2);
  assert.equal(parsed.normalized.mates[0].refs[0].cylindricalFace.diameter, 14);
  assert.equal(parsed.normalized.outputs.formats[0], 'step');
  assert.match(parsed.summary, /装配组件/);
  assert.match(parsed.summary, /圆柱面/);
  assert.match(parsed.summary, /SLDASM/);
  const checked = evaluateChecks(parsed.normalized, { componentCount: 3, mateCount: 2 });
  assert.equal(checked.every((item) => item.pass), true);
  const failed = evaluateChecks(parsed.normalized, { componentCount: 2, mateCount: 1 });
  assert.equal(failed.every((item) => !item.pass), true);
});

test('assembly recipe rejects mixed fields, bad components and bad mates', () => {
  assemblyRejects((r) => { r.type = 'weldment'; }, 'type');
  assemblyRejects((r) => { r.features = []; }, '不支持 features');
  assemblyRejects((r) => { r.components[0].label = ''; }, 'label');
  assemblyRejects((r) => { r.components[0].file = 'reference/实验/plate.step'; }, 'SLDPRT');
  assemblyRejects((r) => { r.components[0].file = 'C:\\parts\\crank.SLDPRT'; }, '工作区内');
  assemblyRejects((r) => { r.components[0].file = '../crank.SLDPRT'; }, '工作区内');
  assemblyRejects((r) => { r.components[1].label = '曲柄体'; }, '重复');
  assemblyRejects((r) => { r.components[0].id = 'bad id'; }, 'id');
  assemblyRejects((r) => { r.mates[0].refs[0] = { component: 'pedal', face: { normal: [0, 1, 0], point: [0, 0, 0] } }; }, 'concentric');
  assemblyRejects((r) => { r.mates[0].refs[0].component = 'missing'; }, '组件 id');
  assemblyRejects((r) => { r.mates[0].type = 'distance'; delete r.mates[0].distance; }, 'distance');
  assemblyRejects((r) => { r.mates[0].label = '曲柄体'; }, '重复');
  assemblyRejects((r) => { r.mates[0].refs = [r.mates[0].refs[0]]; }, '两个');
  assemblyRejects((r) => { r.checks = { bodyCount: 1 }; }, '不支持的字段');
  assemblyRejects((r) => { r.outputs.formats = ['step', 'pdf']; }, '暂时只支持 step');
});

test('wall lamp part and assembly recipes parse', () => {
  const names = ['悬臂座', '翻边轴套', '灯臂插轴'];
  for (const name of names) {
    const parsed = parseRecipeText(fs.readFileSync(path.join(root, 'plans', `${name}.json`), 'utf8'));
    assert.equal(parsed.normalized.kind, 'part');
    assert.equal(parsed.normalized.features.length > 0, true);
    assert.equal(parsed.normalized.checks.bodyCount, 1);
  }
  const assembly = parseRecipeText(fs.readFileSync(path.join(root, 'plans', '壁装阅读灯转轴座装配.json'), 'utf8'));
  assert.equal(assembly.normalized.kind, 'assembly');
  assert.equal(assembly.normalized.components.length, 3);
  assert.equal(assembly.normalized.mates.length, 4);
  assert.equal(assembly.normalized.mates[0].align, 'antialigned');
  assert.equal(assembly.normalized.checks.mateCount, 4);
});

test('wall lamp assembly drawing recipe parses and checks', () => {
  const text = fs.readFileSync(path.join(root, 'plans', '壁装阅读灯转轴座装配图.json'), 'utf8');
  const parsed = parseRecipeText(text, { drawingOutputRoot: 'drawings' });
  assert.equal(parsed.normalized.kind, 'drawing');
  assert.equal(parsed.normalized.views.length, 2);
  assert.equal(parsed.normalized.sections.length, 1);
  assert.equal(parsed.normalized.dimensions.length, 9);
  assert.equal(parsed.normalized.notes.length, 6);
  assert.equal(parsed.normalized.bom.rows.length, 3);
  assert.equal(parsed.normalized.centerlines.length, 7);
  assert.equal(parsed.normalized.titleBlock.drawingNumber, 'J-00');
  assert.deepEqual(parsed.normalized.outputs.formats, ['pdf', 'dwg']);
  assert.match(parsed.summary, /工程图/);
  const metrics = {
    viewCount: 3,
    sectionCount: 1,
    bomRows: 3,
    balloonCount: 3,
    dimensionCount: 9,
    noteCount: 6,
  };
  assert.equal(evaluateChecks(parsed.normalized, metrics).every((item) => item.pass), true);
  assert.equal(evaluateChecks(parsed.normalized, { ...metrics, sectionCount: 0 }).some((item) => !item.pass), true);
});

test('drawing recipe rejects part fields and invalid outputs', () => {
  const base = JSON.parse(fs.readFileSync(path.join(root, 'plans', '壁装阅读灯转轴座装配图.json'), 'utf8'));
  const rejects = (mutate, expected) => {
    const copy = JSON.parse(JSON.stringify(base));
    mutate(copy);
    assert.throws(
      () => parseRecipeText(JSON.stringify(copy)),
      (error) => error instanceof RecipeError && error.message.includes(expected),
    );
  };
  rejects((r) => { r.features = []; }, '不支持 features');
  rejects((r) => { r.components = []; }, '不支持 components');
  rejects((r) => { r.outputs.formats = ['step']; }, '工程图只支持 pdf 和 dwg');
  rejects((r) => { r.sections[0].parent = 'missing'; }, '视图 id');
  rejects((r) => { r.bom.view = 'missing'; }, '视图 id');
  rejects((r) => { r.views = []; }, '至少需要一个基础视图');
  rejects((r) => { r.checks = {}; }, '至少给一个');
});
