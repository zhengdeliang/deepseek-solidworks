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
