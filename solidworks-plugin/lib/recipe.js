import crypto from 'node:crypto';

export class RecipeError extends Error {
  constructor(issues) {
    const list = Array.isArray(issues) ? issues : [String(issues)];
    super(`建模配方有 ${list.length} 处问题：\n${list.map((item) => `- ${item}`).join('\n')}`);
    this.name = 'RecipeError';
    this.issues = list;
  }
}

const ID_PATTERN = /^[A-Za-z_][A-Za-z0-9_]*$/;
const PARAM_PATTERN = /^[A-Za-z_][A-Za-z0-9_]*$/;
const PLANE_BASES = new Set(['Front', 'Top', 'Right']);
const AXES = new Set(['X', 'Y', 'Z']);
const FORMATS = new Set(['step', 'stl', 'pdf', 'dwg']);
const RECIPE_TYPES = new Set(['part', 'assembly', 'drawing']);
const MATE_TYPES = new Set(['coincident', 'concentric', 'distance']);
const MATE_ALIGNS = new Set(['aligned', 'antialigned']);
const FEATURE_KINDS = new Set([
  'extrude', 'revolve', 'hole', 'fillet', 'pattern_linear', 'pattern_circular',
]);
const FEATURE_KEYS = {
  extrude: ['id', 'label', 'kind', 'operation', 'plane', 'profile', 'depth', 'through', 'direction'],
  revolve: ['id', 'label', 'kind', 'operation', 'plane', 'profile', 'axis', 'angle', 'direction'],
  hole: ['id', 'label', 'kind', 'plane', 'positions', 'diameter', 'depth', 'through', 'direction'],
  fillet: ['id', 'label', 'kind', 'radius', 'edges'],
  pattern_linear: ['id', 'label', 'kind', 'features', 'direction', 'count', 'spacing'],
  pattern_circular: ['id', 'label', 'kind', 'features', 'axis', 'count'],
};
const EDGE_KEYS = ['feature', 'direction', 'circular', 'diameter', 'expect'];

function isRecord(value) {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function finiteNumber(value, where, ctx) {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  ctx.error(where, '必须是有限数字');
  return 0;
}

function positiveNumber(value, where, ctx) {
  const n = finiteNumber(value, where, ctx);
  if (n <= 0) ctx.error(where, '必须大于 0');
  return n;
}

function integer(value, where, ctx) {
  const n = finiteNumber(value, where, ctx);
  if (!Number.isInteger(n)) ctx.error(where, '必须是整数');
  return n;
}

function boolean(value, where, ctx) {
  if (typeof value !== 'boolean') {
    ctx.error(where, '必须是 true 或 false');
    return false;
  }
  return value;
}

function nonEmptyString(value, where, ctx, max = 500) {
  if (typeof value !== 'string' || value.trim() === '') {
    ctx.error(where, '不能为空');
    return '';
  }
  if (value.length > max) ctx.error(where, `不能超过 ${max} 个字符`);
  return value.trim();
}

function checkKeys(value, allowed, where, ctx) {
  for (const key of Object.keys(value)) {
    if (!allowed.includes(key)) ctx.error(`${where}.${key}`, '不支持的字段');
  }
}

function point2(value, where, ctx) {
  if (!Array.isArray(value) || value.length !== 2) {
    ctx.error(where, '必须是两个数的数组');
    return [0, 0];
  }
  return [
    finiteNumber(value[0], `${where}[0]`, ctx),
    finiteNumber(value[1], `${where}[1]`, ctx),
  ];
}

function point3(value, where, ctx) {
  if (!Array.isArray(value) || value.length !== 3) {
    ctx.error(where, '必须是三个数的数组');
    return [0, 0, 0];
  }
  return value.map((item, index) => finiteNumber(item, `${where}[${index}]`, ctx));
}

function numberRef(value, where, ctx) {
  if (typeof value === 'string') {
    if (!value.startsWith('$') || !PARAM_PATTERN.test(value.slice(1))) {
      ctx.error(where, '字符串只能写成 $参数名 的形式');
      return 0;
    }
    const name = value.slice(1);
    if (!Object.hasOwn(ctx.parameters, name)) {
      ctx.error(where, `引用了不存在的参数 $${name}`);
      return 0;
    }
    return ctx.parameters[name];
  }
  return finiteNumber(value, where, ctx);
}

function positiveRef(value, where, ctx) {
  const n = numberRef(value, where, ctx);
  if (n <= 0) ctx.error(where, '必须大于 0');
  return n;
}

function resolveVec2(value, where, ctx) {
  if (!Array.isArray(value) || value.length !== 2) {
    ctx.error(where, '必须是两个数的数组');
    return [0, 0];
  }
  return [
    numberRef(value[0], `${where}[0]`, ctx),
    numberRef(value[1], `${where}[1]`, ctx),
  ];
}

function resolveVec3(value, where, ctx) {
  if (!Array.isArray(value) || value.length !== 3) {
    ctx.error(where, '必须是三个数的数组');
    return [0, 0, 0];
  }
  return value.map((item, index) => numberRef(item, `${where}[${index}]`, ctx));
}

function validateUnit(value, where, ctx) {
  if (typeof value !== 'string') {
    ctx.error(where, '必须是 mm');
    return 'mm';
  }
  if (value !== 'mm') ctx.error(where, '第一版只支持 mm');
  return value;
}

function validateRecipeName(value, ctx) {
  if (typeof value !== 'string' || value.trim() === '') {
    ctx.error('name', '不能为空');
    return '';
  }
  const name = value.trim();
  if (name.length > 60) ctx.error('name', '不能超过 60 个字符');
  if (name === '.' || name === '..' || name.startsWith('.')) {
    ctx.error('name', '不能以点开头');
  }
  if (/[<>:"\/\\|?*\u0000-\u001F]/.test(name)) {
    ctx.error('name', '不能包含 Windows 文件名禁用字符 < > : " / \\ | ? * 或控制字符');
  }
  if (/[. ]$/.test(name)) ctx.error('name', '不能以点或空格结尾');
  if (/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\..*)?$/i.test(name)) {
    ctx.error('name', '不能使用 Windows 保留设备名');
  }
  return name;
}

function validatePlane(value, where, ctx) {
  if (!isRecord(value)) {
    ctx.error(where, '必须是 { base, offset } 或 { datum } 对象');
    return { base: 'Top', offset: 0 };
  }
  if (Object.hasOwn(value, 'datum')) {
    checkKeys(value, ['datum'], where, ctx);
    if (typeof value.datum !== 'string' || !ctx.planeIds.has(value.datum)) {
      ctx.error(`${where}.datum`, '必须引用顶层 planes 里定义的自定义基准面 id');
    }
    return { datum: value.datum };
  }
  checkKeys(value, ['base', 'offset'], where, ctx);
  if (!PLANE_BASES.has(value.base)) {
    ctx.error(`${where}.base`, '只能是 Front、Top 或 Right');
  }
  const offset = value.offset === undefined ? 0 : numberRef(value.offset, `${where}.offset`, ctx);
  return { base: value.base, offset };
}

function validateCustomPlanes(rawPlanes, ctx) {
  if (rawPlanes === undefined) return [];
  if (!Array.isArray(rawPlanes)) {
    ctx.error('planes', '必须是数组');
    return [];
  }
  const planes = [];
  rawPlanes.forEach((item, index) => {
    const at = `planes[${index}]`;
    if (!isRecord(item)) {
      ctx.error(at, '必须是对象');
      return;
    }
    checkKeys(item, ['id', 'label', 'origin', 'u', 'v'], at, ctx);
    if (typeof item.id !== 'string' || !ID_PATTERN.test(item.id)) {
      ctx.error(`${at}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    } else if (ctx.planeIds.has(item.id)) {
      ctx.error(`${at}.id`, `id ${JSON.stringify(item.id)} 重复`);
    }
    let label = '';
    if (typeof item.label !== 'string' || item.label.trim() === '') {
      ctx.error(`${at}.label`, '必须给基准面的中文显示名 label，例如「支管法兰面」');
    } else {
      label = item.label.trim();
      if (label.length > 40) ctx.error(`${at}.label`, '不能超过 40 个字符');
      if (/[@\r\n\t]/.test(label)) ctx.error(`${at}.label`, '不能包含 @ 或控制字符');
      if (ctx.featureLabels.has(label)) ctx.error(`${at}.label`, `label ${JSON.stringify(label)} 重复`);
      ctx.featureLabels.add(label);
    }
    const origin = resolveVec3(item.origin, `${at}.origin`, ctx);
    const u = resolveVec3(item.u, `${at}.u`, ctx);
    const v = resolveVec3(item.v, `${at}.v`, ctx);
    const ul = Math.hypot(...u);
    const vl = Math.hypot(...v);
    const dot = u[0] * v[0] + u[1] * v[1] + u[2] * v[2];
    if (Math.abs(ul - 1) > 1e-3 || Math.abs(vl - 1) > 1e-3) {
      ctx.error(`${at}.u`, 'u 和 v 必须是单位向量（长度都等于 1）');
    }
    if (Math.abs(dot) > 1e-3) {
      ctx.error(`${at}.u`, 'u 和 v 必须正交（点积为 0）');
    }
    if (typeof item.id === 'string' && ID_PATTERN.test(item.id) && !ctx.planeIds.has(item.id)) {
      ctx.planeIds.add(item.id);
      planes.push({ id: item.id, label, origin, u, v });
    }
  });
  return planes;
}

function arcEndpoints(center, radius, startAngle, endAngle) {
  const toPoint = (angle) => {
    const rad = (angle * Math.PI) / 180;
    return [center[0] + radius * Math.cos(rad), center[1] + radius * Math.sin(rad)];
  };
  return [toPoint(startAngle), toPoint(endAngle)];
}

function nearlyEqual(a, b) {
  return Math.abs(a - b) <= 1e-5;
}

function samePoint(a, b) {
  return nearlyEqual(a[0], b[0]) && nearlyEqual(a[1], b[1]);
}

function validateSegments(items, where, ctx) {
  if (!Array.isArray(items) || items.length < 2) {
    ctx.error(where, '至少需要两条线段');
    return [];
  }
  const normalized = [];
  let first = null;
  let previousEnd = null;
  items.forEach((item, index) => {
    const at = `${where}[${index}]`;
    if (!isRecord(item)) {
      ctx.error(at, '必须是对象');
      return;
    }
    if (item.type === 'line') {
      checkKeys(item, ['type', 'from', 'to'], at, ctx);
      const from = resolveVec2(item.from, `${at}.from`, ctx);
      const to = resolveVec2(item.to, `${at}.to`, ctx);
      if (samePoint(from, to)) ctx.error(at, '线段长度不能为 0');
      normalized.push({ type: 'line', from, to });
      if (first === null) first = from;
      if (previousEnd !== null && !samePoint(previousEnd, from)) {
        ctx.error(at, '和前一段的终点没有接上');
      }
      previousEnd = to;
      return;
    }
    if (item.type === 'arc') {
      checkKeys(item, ['type', 'center', 'radius', 'startAngle', 'endAngle', 'clockwise'], at, ctx);
      const center = resolveVec2(item.center, `${at}.center`, ctx);
      const radius = positiveRef(item.radius, `${at}.radius`, ctx);
      const startAngle = numberRef(item.startAngle, `${at}.startAngle`, ctx);
      const endAngle = numberRef(item.endAngle, `${at}.endAngle`, ctx);
      const clockwise = item.clockwise === undefined ? false : boolean(item.clockwise, `${at}.clockwise`, ctx);
      if (Math.abs(((endAngle - startAngle) % 360 + 360) % 360) < 1e-6) {
        ctx.error(at, '圆弧起点和终点不能重合；整圆请用 circle 轮廓');
      }
      const [from, to] = arcEndpoints(center, radius, startAngle, endAngle);
      normalized.push({
        type: 'arc', center, radius, startAngle, endAngle, clockwise, from, to,
      });
      if (first === null) first = from;
      if (previousEnd !== null && !samePoint(previousEnd, from)) {
        ctx.error(at, '和前一段的终点没有接上');
      }
      previousEnd = to;
      return;
    }
    ctx.error(`${at}.type`, '只能是 line 或 arc');
  });
  if (first !== null && previousEnd !== null && !samePoint(first, previousEnd)) {
    ctx.error(where, '整个轮廓没有闭合');
  }
  return normalized;
}

function validateProfile(value, where, ctx) {
  if (!isRecord(value)) {
    ctx.error(where, '必须是轮廓对象');
    return null;
  }
  if (value.type === 'rectangle') {
    checkKeys(value, ['type', 'center', 'width', 'height'], where, ctx);
    const center = resolveVec2(value.center, `${where}.center`, ctx);
    const width = positiveRef(value.width, `${where}.width`, ctx);
    const height = positiveRef(value.height, `${where}.height`, ctx);
    return { type: 'rectangle', center, width, height };
  }
  if (value.type === 'circle') {
    checkKeys(value, ['type', 'center', 'diameter'], where, ctx);
    const center = resolveVec2(value.center, `${where}.center`, ctx);
    const diameter = positiveRef(value.diameter, `${where}.diameter`, ctx);
    return { type: 'circle', center, diameter };
  }
  if (value.type === 'polygon') {
    checkKeys(value, ['type', 'points'], where, ctx);
    if (!Array.isArray(value.points) || value.points.length < 3) {
      ctx.error(`${where}.points`, '至少需要三个点');
      return null;
    }
    const points = value.points.map((point, index) => resolveVec2(point, `${where}.points[${index}]`, ctx));
    for (let i = 0; i < points.length; i += 1) {
      const next = points[(i + 1) % points.length];
      if (samePoint(points[i], next)) ctx.error(`${where}.points[${i}]`, '相邻点不能重合');
    }
    return { type: 'polygon', points };
  }
  if (value.type === 'segments') {
    checkKeys(value, ['type', 'items'], where, ctx);
    return { type: 'segments', items: validateSegments(value.items, `${where}.items`, ctx) };
  }
  ctx.error(`${where}.type`, '只能是 rectangle、circle、polygon 或 segments');
  return null;
}

function validateDirection(value, where, ctx, allowSymmetric = true) {
  const allowed = allowSymmetric ? ['forward', 'reverse', 'symmetric'] : ['forward', 'reverse'];
  if (value === undefined) return 'forward';
  if (!allowed.includes(value)) {
    ctx.error(where, `只能是 ${allowed.join('、')}`);
    return 'forward';
  }
  return value;
}

function validateExtrude(raw, base, ctx) {
  checkKeys(raw, FEATURE_KEYS.extrude, base, ctx);
  if (raw.operation !== 'boss' && raw.operation !== 'cut') {
    ctx.error(`${base}.operation`, '必须是 boss 或 cut');
  }
  const plane = validatePlane(raw.plane, `${base}.plane`, ctx);
  const profile = validateProfile(raw.profile, `${base}.profile`, ctx);
  const direction = validateDirection(raw.direction, `${base}.direction`, ctx);
  const depth = raw.depth === undefined ? undefined : positiveRef(raw.depth, `${base}.depth`, ctx);
  let through = false;
  if (raw.through !== undefined) through = boolean(raw.through, `${base}.through`, ctx);
  if (raw.operation === 'boss') {
    if (through) ctx.error(`${base}.through`, '凸台不能用通孔选项，请给 depth');
    if (depth === undefined) ctx.error(`${base}.depth`, '凸台必须给深度');
  } else if (through) {
    if (depth !== undefined) ctx.error(`${base}.depth`, 'through 为 true 时不要再给 depth');
  } else if (depth === undefined) {
    ctx.error(`${base}.depth`, '切除必须给 depth 或把 through 设为 true');
  }
  const result = {
    id: raw.id,
    kind: 'extrude',
    operation: raw.operation,
    plane,
    profile,
    direction,
  };
  if (through) result.through = true;
  else if (depth !== undefined) result.depth = depth;
  return result;
}

function validateRevolve(raw, base, ctx) {
  checkKeys(raw, FEATURE_KEYS.revolve, base, ctx);
  if (raw.operation !== 'boss' && raw.operation !== 'cut') {
    ctx.error(`${base}.operation`, '必须是 boss 或 cut');
  }
  const plane = validatePlane(raw.plane, `${base}.plane`, ctx);
  const profile = validateProfile(raw.profile, `${base}.profile`, ctx);
  let axis = null;
  if (!isRecord(raw.axis)) {
    ctx.error(`${base}.axis`, '必须是 { direction, position }');
  } else {
    checkKeys(raw.axis, ['direction', 'position'], `${base}.axis`, ctx);
    if (raw.axis.direction !== 'u' && raw.axis.direction !== 'v') {
      ctx.error(`${base}.axis.direction`, '只能是 u 或 v');
    }
    axis = {
      direction: raw.axis.direction,
      position: numberRef(raw.axis.position, `${base}.axis.position`, ctx),
    };
  }
  const angle = raw.angle === undefined ? 360 : positiveRef(raw.angle, `${base}.angle`, ctx);
  if (angle > 360) ctx.error(`${base}.angle`, '不能超过 360 度');
  const direction = validateDirection(raw.direction, `${base}.direction`, ctx, false);
  return {
    id: raw.id,
    kind: 'revolve',
    operation: raw.operation,
    plane,
    profile,
    axis,
    angle,
    direction,
  };
}

function validateHole(raw, base, ctx) {
  checkKeys(raw, FEATURE_KEYS.hole, base, ctx);
  const plane = validatePlane(raw.plane, `${base}.plane`, ctx);
  if (!Array.isArray(raw.positions) || raw.positions.length === 0) {
    ctx.error(`${base}.positions`, '至少需要一个孔中心');
  }
  const positions = Array.isArray(raw.positions)
    ? raw.positions.map((point, index) => resolveVec2(point, `${base}.positions[${index}]`, ctx))
    : [];
  const diameter = positiveRef(raw.diameter, `${base}.diameter`, ctx);
  const direction = validateDirection(raw.direction, `${base}.direction`, ctx);
  const depth = raw.depth === undefined ? undefined : positiveRef(raw.depth, `${base}.depth`, ctx);
  let through = false;
  if (raw.through !== undefined) through = boolean(raw.through, `${base}.through`, ctx);
  if (through) {
    if (depth !== undefined) ctx.error(`${base}.depth`, 'through 为 true 时不要再给 depth');
  } else if (depth === undefined) {
    ctx.error(`${base}.depth`, '盲孔必须给 depth，通孔请把 through 设为 true');
  }
  const result = {
    id: raw.id,
    kind: 'hole',
    plane,
    positions,
    diameter,
    direction,
  };
  if (through) result.through = true;
  else if (depth !== undefined) result.depth = depth;
  return result;
}

function validateFillet(raw, base, priorIds, ctx) {
  checkKeys(raw, FEATURE_KEYS.fillet, base, ctx);
  const radius = positiveRef(raw.radius, `${base}.radius`, ctx);
  let edges = null;
  if (!isRecord(raw.edges)) {
    ctx.error(`${base}.edges`, '必须是选边条件对象');
  } else {
    checkKeys(raw.edges, EDGE_KEYS, `${base}.edges`, ctx);
    const circular = raw.edges.circular === undefined
      ? false
      : boolean(raw.edges.circular, `${base}.edges.circular`, ctx);
    if (raw.edges.direction !== undefined && !AXES.has(raw.edges.direction)) {
      ctx.error(`${base}.edges.direction`, '只能是 X、Y 或 Z');
    }
    if (!circular && raw.edges.direction === undefined) {
      ctx.error(`${base}.edges`, '至少指定 direction 或 circular: true');
    }
    if (circular && raw.edges.direction !== undefined) {
      ctx.error(`${base}.edges`, 'direction 和 circular 只能选一种，不要混在一起');
    }
    if (raw.edges.diameter !== undefined) {
      positiveRef(raw.edges.diameter, `${base}.edges.diameter`, ctx);
      if (!circular) ctx.error(`${base}.edges.diameter`, '只有 circular: true 才能给 diameter');
    }
    if (raw.edges.feature !== undefined && !priorIds.has(raw.edges.feature)) {
      ctx.error(`${base}.edges.feature`, `没有更早创建的特征 ${JSON.stringify(raw.edges.feature)}`);
    }
    let expect;
    if (raw.edges.expect !== undefined) {
      expect = integer(raw.edges.expect, `${base}.edges.expect`, ctx);
      if (expect < 1) ctx.error(`${base}.edges.expect`, '必须大于等于 1');
    }
    edges = {
      ...(raw.edges.feature !== undefined ? { feature: raw.edges.feature } : {}),
      ...(raw.edges.direction !== undefined ? { direction: raw.edges.direction } : {}),
      ...(circular ? { circular: true } : {}),
      ...(raw.edges.diameter !== undefined ? { diameter: positiveRef(raw.edges.diameter, `${base}.edges.diameter`, ctx) } : {}),
      ...(expect !== undefined ? { expect } : {}),
    };
  }
  return { id: raw.id, kind: 'fillet', radius, edges };
}

function validateFeatureList(raw, base, ctx) {
  if (!Array.isArray(raw.features) || raw.features.length === 0) {
    ctx.error(`${base}.features`, '至少需要一个特征');
    return [];
  }
  const ids = [];
  for (const item of raw.features) {
    if (typeof item !== 'string' || !ctx.featureIds.has(item)) {
      ctx.error(`${base}.features`, `特征 ${JSON.stringify(item)} 不存在或不在前面`);
    } else {
      ids.push(item);
    }
  }
  return ids;
}

function validateLinearPattern(raw, base, ctx) {
  checkKeys(raw, FEATURE_KEYS.pattern_linear, base, ctx);
  const features = validateFeatureList(raw, base, ctx);
  if (!AXES.has(raw.direction)) ctx.error(`${base}.direction`, '只能是 X、Y 或 Z');
  const count = integer(raw.count, `${base}.count`, ctx);
  if (count < 2 || count > 50) ctx.error(`${base}.count`, '必须在 2 到 50 之间');
  const spacing = positiveRef(raw.spacing, `${base}.spacing`, ctx);
  return {
    id: raw.id, kind: 'pattern_linear', features, direction: raw.direction, count, spacing,
  };
}

function validateCircularPattern(raw, base, ctx) {
  checkKeys(raw, FEATURE_KEYS.pattern_circular, base, ctx);
  const features = validateFeatureList(raw, base, ctx);
  if (!AXES.has(raw.axis)) ctx.error(`${base}.axis`, '只能是 X、Y 或 Z');
  const count = integer(raw.count, `${base}.count`, ctx);
  if (count < 2 || count > 50) ctx.error(`${base}.count`, '必须在 2 到 50 之间');
  return { id: raw.id, kind: 'pattern_circular', features, axis: raw.axis, count };
}

function vectorLength(vector) {
  return Math.hypot(vector[0], vector[1], vector[2]);
}

function validateDisplayLabel(value, where, ctx, used, what) {
  if (typeof value !== 'string' || value.trim() === '') {
    ctx.error(where, `必须给${what}的中文显示名 label`);
    return '';
  }
  const label = value.trim();
  if (label.length > 40) ctx.error(where, '不能超过 40 个字符');
  if (/[@\r\n\t]/.test(label)) ctx.error(where, '不能包含 @ 或控制字符');
  if (used.has(label)) ctx.error(where, `label ${JSON.stringify(label)} 重复`);
  used.add(label);
  return label;
}

function validateComponentFile(value, where, ctx) {
  if (typeof value !== 'string' || value.trim() === '') {
    ctx.error(where, '不能为空');
    return '';
  }
  const file = value.trim();
  if (!/\.sldprt$/i.test(file)) {
    ctx.error(where, '必须是 .SLDPRT 零件文件');
  }
  if (/^(?:[A-Za-z]:[\\/]|\\\\|\/)/.test(file) || file.split(/[\\/]/).includes('..')) {
    ctx.error(where, '必须是当前工作区内的相对路径');
  }
  return file;
}

function validateAssemblyComponents(raw, ctx) {
  if (!Array.isArray(raw) || raw.length === 0) {
    ctx.error('components', '至少需要一个装配组件');
    return [];
  }
  const components = [];
  raw.forEach((item, index) => {
    const at = `components[${index}]`;
    if (!isRecord(item)) {
      ctx.error(at, '必须是对象');
      return;
    }
    checkKeys(item, ['id', 'label', 'file', 'fixed', 'position'], at, ctx);
    if (typeof item.id !== 'string' || !ID_PATTERN.test(item.id)) {
      ctx.error(`${at}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    } else if (ctx.componentIds.has(item.id)) {
      ctx.error(`${at}.id`, `id ${JSON.stringify(item.id)} 重复`);
    }
    const label = validateDisplayLabel(item.label, `${at}.label`, ctx, ctx.assemblyLabels, '装配组件');
    const file = validateComponentFile(item.file, `${at}.file`, ctx);
    const fixed = item.fixed === undefined ? false : boolean(item.fixed, `${at}.fixed`, ctx);
    const component = {
      id: item.id,
      label,
      file,
      fixed,
    };
    if (item.position !== undefined) component.position = resolveVec3(item.position, `${at}.position`, ctx);
    if (typeof item.id === 'string' && ID_PATTERN.test(item.id) && !ctx.componentIds.has(item.id)) {
      ctx.componentIds.add(item.id);
      components.push(component);
    }
  });
  return components;
}

function validateMateRef(raw, where, ctx) {
  if (!isRecord(raw)) {
    ctx.error(where, '必须是配合引用对象');
    return null;
  }
  checkKeys(raw, ['component', 'plane', 'face', 'circularEdge', 'cylindricalFace'], where, ctx);
  if (typeof raw.component !== 'string' || !ctx.componentIds.has(raw.component)) {
    ctx.error(`${where}.component`, '必须引用 components 里定义的组件 id');
    return null;
  }
  const selectors = ['plane', 'face', 'circularEdge', 'cylindricalFace'].filter((key) => raw[key] !== undefined);
  if (selectors.length !== 1) {
    ctx.error(where, '必须且只能给 plane、face、circularEdge、cylindricalFace 中的一个引用');
    return null;
  }
  const selector = selectors[0];
  const ref = { component: raw.component };
  if (selector === 'plane') {
    if (typeof raw.plane !== 'string' || raw.plane.trim() === '') {
      ctx.error(`${where}.plane`, '必须给零件里的参考平面名称');
      return null;
    }
    ref.plane = raw.plane.trim();
    return ref;
  }
  if (selector === 'face') {
    if (!isRecord(raw.face)) {
      ctx.error(`${where}.face`, '必须是 { normal, point, ... } 对象');
      return null;
    }
    checkKeys(raw.face, ['normal', 'point', 'tolerance', 'area', 'areaTolerance'], `${where}.face`, ctx);
    if (raw.face.normal === undefined || raw.face.point === undefined) {
      ctx.error(`${where}.face`, '必须给 normal 和 point');
      return null;
    }
    const normal = resolveVec3(raw.face.normal, `${where}.face.normal`, ctx);
    if (vectorLength(normal) < 1e-6) ctx.error(`${where}.face.normal`, '不能是零向量');
    const point = resolveVec3(raw.face.point, `${where}.face.point`, ctx);
    let tolerance = 0.1;
    if (raw.face.tolerance !== undefined) {
      tolerance = finiteNumber(raw.face.tolerance, `${where}.face.tolerance`, ctx);
      if (tolerance < 0) ctx.error(`${where}.face.tolerance`, '不能小于 0');
    }
    ref.face = { normal, point, tolerance };
    if (raw.face.area !== undefined) ref.face.area = positiveRef(raw.face.area, `${where}.face.area`, ctx);
    if (raw.face.areaTolerance !== undefined) {
      const areaTolerance = finiteNumber(raw.face.areaTolerance, `${where}.face.areaTolerance`, ctx);
      if (areaTolerance < 0) ctx.error(`${where}.face.areaTolerance`, '不能小于 0');
      ref.face.areaTolerance = areaTolerance;
    } else if (ref.face.area !== undefined) {
      ref.face.areaTolerance = 0.1;
    }
    return ref;
  }
  if (selector === 'circularEdge') {
    if (!isRecord(raw.circularEdge)) {
      ctx.error(`${where}.circularEdge`, '必须是 { diameter, ... } 对象');
      return null;
    }
    checkKeys(raw.circularEdge, ['diameter', 'center', 'axis', 'tolerance'], `${where}.circularEdge`, ctx);
    if (raw.circularEdge.diameter === undefined) {
      ctx.error(`${where}.circularEdge.diameter`, '必须给圆边直径');
      return null;
    }
    let tolerance = 0.1;
    if (raw.circularEdge.tolerance !== undefined) {
      tolerance = finiteNumber(raw.circularEdge.tolerance, `${where}.circularEdge.tolerance`, ctx);
      if (tolerance < 0) ctx.error(`${where}.circularEdge.tolerance`, '不能小于 0');
    }
    ref.circularEdge = {
      diameter: positiveRef(raw.circularEdge.diameter, `${where}.circularEdge.diameter`, ctx),
      tolerance,
    };
    if (raw.circularEdge.center !== undefined) {
      ref.circularEdge.center = resolveVec3(raw.circularEdge.center, `${where}.circularEdge.center`, ctx);
    }
    if (raw.circularEdge.axis !== undefined) {
      const axis = resolveVec3(raw.circularEdge.axis, `${where}.circularEdge.axis`, ctx);
      if (vectorLength(axis) < 1e-6) ctx.error(`${where}.circularEdge.axis`, '不能是零向量');
      ref.circularEdge.axis = axis;
    }
    return ref;
  }
  if (!isRecord(raw.cylindricalFace)) {
    ctx.error(`${where}.cylindricalFace`, '必须是 { diameter, ... } 对象');
    return null;
  }
  checkKeys(raw.cylindricalFace, ['diameter', 'center', 'axis', 'tolerance', 'area', 'areaTolerance'], `${where}.cylindricalFace`, ctx);
  if (raw.cylindricalFace.diameter === undefined) {
    ctx.error(`${where}.cylindricalFace.diameter`, '必须给圆柱面直径');
    return null;
  }
  let cylinderTolerance = 0.1;
  if (raw.cylindricalFace.tolerance !== undefined) {
    cylinderTolerance = finiteNumber(raw.cylindricalFace.tolerance, `${where}.cylindricalFace.tolerance`, ctx);
    if (cylinderTolerance < 0) ctx.error(`${where}.cylindricalFace.tolerance`, '不能小于 0');
  }
  ref.cylindricalFace = {
    diameter: positiveRef(raw.cylindricalFace.diameter, `${where}.cylindricalFace.diameter`, ctx),
    tolerance: cylinderTolerance,
  };
  if (raw.cylindricalFace.center !== undefined) {
    ref.cylindricalFace.center = resolveVec3(raw.cylindricalFace.center, `${where}.cylindricalFace.center`, ctx);
  }
  if (raw.cylindricalFace.axis !== undefined) {
    const axis = resolveVec3(raw.cylindricalFace.axis, `${where}.cylindricalFace.axis`, ctx);
    if (vectorLength(axis) < 1e-6) ctx.error(`${where}.cylindricalFace.axis`, '不能是零向量');
    ref.cylindricalFace.axis = axis;
  }
  if (raw.cylindricalFace.area !== undefined) ref.cylindricalFace.area = positiveRef(raw.cylindricalFace.area, `${where}.cylindricalFace.area`, ctx);
  if (raw.cylindricalFace.areaTolerance !== undefined) {
    const areaTolerance = finiteNumber(raw.cylindricalFace.areaTolerance, `${where}.cylindricalFace.areaTolerance`, ctx);
    if (areaTolerance < 0) ctx.error(`${where}.cylindricalFace.areaTolerance`, '不能小于 0');
    ref.cylindricalFace.areaTolerance = areaTolerance;
  } else if (ref.cylindricalFace.area !== undefined) {
    ref.cylindricalFace.areaTolerance = 0.1;
  }
  return ref;
}

function validateAssemblyMates(raw, ctx) {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) {
    ctx.error('mates', '必须是数组');
    return [];
  }
  const mates = [];
  raw.forEach((item, index) => {
    const at = `mates[${index}]`;
    if (!isRecord(item)) {
      ctx.error(at, '必须是对象');
      return;
    }
    checkKeys(item, ['id', 'label', 'type', 'refs', 'align', 'flip', 'distance'], at, ctx);
    if (typeof item.id !== 'string' || !ID_PATTERN.test(item.id)) {
      ctx.error(`${at}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    } else if (ctx.mateIds.has(item.id)) {
      ctx.error(`${at}.id`, `id ${JSON.stringify(item.id)} 重复`);
    }
    const label = validateDisplayLabel(item.label, `${at}.label`, ctx, ctx.assemblyLabels, '配合');
    if (!MATE_TYPES.has(item.type)) {
      ctx.error(`${at}.type`, '只能是 coincident、concentric 或 distance');
    }
    let refs = null;
    if (!Array.isArray(item.refs) || item.refs.length !== 2) {
      ctx.error(`${at}.refs`, '必须正好给两个配合引用');
    } else {
      refs = item.refs.map((ref, refIndex) => validateMateRef(ref, `${at}.refs[${refIndex}]`, ctx));
    }
    if (refs && refs[0] && refs[1]) {
      const planarA = Boolean(refs[0].plane || refs[0].face);
      const planarB = Boolean(refs[1].plane || refs[1].face);
      if (item.type === 'concentric') {
        const roundA = Boolean(refs[0].circularEdge || refs[0].cylindricalFace);
        const roundB = Boolean(refs[1].circularEdge || refs[1].cylindricalFace);
        if (!(roundA && roundB)) {
          ctx.error(`${at}.refs`, 'concentric 需要两个 circularEdge 或 cylindricalFace 引用');
        }
      }
      if ((item.type === 'coincident' || item.type === 'distance') && !(planarA && planarB)) {
        ctx.error(`${at}.refs`, `${item.type} 需要两个 plane 或 face 引用`);
      }
    }
    let align = 'aligned';
    if (item.align !== undefined) {
      if (!MATE_ALIGNS.has(item.align)) ctx.error(`${at}.align`, '只能是 aligned 或 antialigned');
      else align = item.align;
    }
    const flip = item.flip === undefined ? false : boolean(item.flip, `${at}.flip`, ctx);
    let distance;
    if (item.type === 'distance') {
      if (item.distance === undefined) ctx.error(`${at}.distance`, 'distance 配合必须给 distance');
      else distance = positiveRef(item.distance, `${at}.distance`, ctx);
    } else if (item.distance !== undefined) {
      ctx.error(`${at}.distance`, '只有 distance 配合才能给 distance');
    }
    const mate = {
      id: item.id,
      label,
      type: item.type,
      refs,
      align,
      flip,
    };
    if (distance !== undefined) mate.distance = distance;
    if (typeof item.id === 'string' && ID_PATTERN.test(item.id) && !ctx.mateIds.has(item.id)) {
      ctx.mateIds.add(item.id);
      mates.push(mate);
    }
  });
  return mates;
}

function validateAssemblyChecks(value, ctx) {
  if (value === undefined) {
    ctx.error('checks', '至少给 componentCount、mateCount 或 bbox 之一，作为装配后检查');
    return {};
  }
  if (!isRecord(value)) {
    ctx.error('checks', '必须是对象');
    return {};
  }
  checkKeys(value, ['componentCount', 'mateCount', 'bbox', 'bboxTolerance'], 'checks', ctx);
  const result = {};
  let hasCheck = false;
  if (value.componentCount !== undefined) {
    const count = integer(value.componentCount, 'checks.componentCount', ctx);
    if (count < 1) ctx.error('checks.componentCount', '必须大于等于 1');
    result.componentCount = count;
    hasCheck = true;
  }
  if (value.mateCount !== undefined) {
    const count = integer(value.mateCount, 'checks.mateCount', ctx);
    if (count < 0) ctx.error('checks.mateCount', '不能小于 0');
    result.mateCount = count;
    hasCheck = true;
  }
  if (value.bbox !== undefined) {
    if (!isRecord(value.bbox)) ctx.error('checks.bbox', '必须是 { min, max }');
    else {
      checkKeys(value.bbox, ['min', 'max'], 'checks.bbox', ctx);
      const min = point3(value.bbox.min, 'checks.bbox.min', ctx);
      const max = point3(value.bbox.max, 'checks.bbox.max', ctx);
      for (let i = 0; i < 3; i += 1) {
        if (min[i] > max[i]) ctx.error('checks.bbox', `第 ${i + 1} 个方向 min 不能大于 max`);
      }
      result.bbox = { min, max };
      hasCheck = true;
    }
  }
  if (value.bboxTolerance !== undefined) {
    const tolerance = finiteNumber(value.bboxTolerance, 'checks.bboxTolerance', ctx);
    if (tolerance < 0) ctx.error('checks.bboxTolerance', '不能小于 0');
    result.bboxTolerance = tolerance;
  }
  if (!hasCheck) ctx.error('checks', '至少给 componentCount、mateCount 或 bbox 之一，作为装配后检查');
  if (result.bbox !== undefined && result.bboxTolerance === undefined) result.bboxTolerance = 0.1;
  return result;
}

function validateFeature(raw, base, priorIds, ctx) {
  if (!isRecord(raw)) {
    ctx.error(base, '必须是对象');
    return null;
  }
  if (typeof raw.id !== 'string' || !ID_PATTERN.test(raw.id)) {
    ctx.error(`${base}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    raw = { ...raw, id: `invalid_${ctx.featureIds.size}_${ctx.copyCounter += 1}` };
  }
  if (ctx.featureIds.has(raw.id)) ctx.error(`${base}.id`, `id ${JSON.stringify(raw.id)} 重复`);
  if (ctx.planeIds.has(raw.id)) ctx.error(`${base}.id`, `id ${JSON.stringify(raw.id)} 和自定义基准面 id 重名`);
  let label = '';
  if (typeof raw.label !== 'string' || raw.label.trim() === '') {
    ctx.error(`${base}.label`, '必须给 SolidWorks 特征树显示名 label；没有特殊要求时用中文，例如「左端凸台」');
  } else {
    label = raw.label.trim();
    if (label.length > 40) ctx.error(`${base}.label`, '不能超过 40 个字符');
    if (/[@\r\n\t]/.test(label)) ctx.error(`${base}.label`, '不能包含 @ 或控制字符');
    if (ctx.featureLabels.has(label)) ctx.error(`${base}.label`, `label ${JSON.stringify(label)} 重复`);
    ctx.featureLabels.add(label);
  }
  if (!FEATURE_KINDS.has(raw.kind)) {
    ctx.error(`${base}.kind`, '不是支持的建模操作');
    return null;
  }
  let feature = null;
  switch (raw.kind) {
    case 'extrude': feature = validateExtrude(raw, base, ctx); break;
    case 'revolve': feature = validateRevolve(raw, base, ctx); break;
    case 'hole': feature = validateHole(raw, base, ctx); break;
    case 'fillet': feature = validateFillet(raw, base, priorIds, ctx); break;
    case 'pattern_linear': feature = validateLinearPattern(raw, base, ctx); break;
    case 'pattern_circular': feature = validateCircularPattern(raw, base, ctx); break;
    default: return null;
  }
  if (feature) feature.label = label;
  return feature;
}

function point23(value, where, ctx) {
  if (!Array.isArray(value) || (value.length !== 2 && value.length !== 3)) {
    ctx.error(where, '必须是两个或三个数的数组');
    return [0, 0];
  }
  return value.map((item, index) => finiteNumber(item, `${where}[${index}]`, ctx));
}

function validateDrawingViews(raw, ctx) {
  if (!Array.isArray(raw) || raw.length === 0) {
    ctx.error('views', '至少需要一个基础视图');
    return [];
  }
  const ids = new Set();
  const result = [];
  raw.forEach((item, index) => {
    const at = `views[${index}]`;
    if (!isRecord(item)) { ctx.error(at, '必须是对象'); return; }
    checkKeys(item, ['id', 'orientation', 'label', 'position'], at, ctx);
    const id = nonEmptyString(item.id, `${at}.id`, ctx, 80);
    if (!ID_PATTERN.test(id)) ctx.error(`${at}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    if (ids.has(id)) ctx.error(`${at}.id`, 'id 重复');
    ids.add(id);
    const orientation = nonEmptyString(item.orientation, `${at}.orientation`, ctx, 80);
    if (item.label !== undefined && typeof item.label !== 'string') ctx.error(`${at}.label`, '必须是字符串');
    result.push({
      id,
      orientation,
      label: typeof item.label === 'string' ? item.label : '',
      position: point2(item.position, `${at}.position`, ctx),
    });
  });
  return { views: result, ids };
}

function validateDrawingSections(raw, viewIds, ctx) {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) { ctx.error('sections', '必须是数组'); return []; }
  const result = [];
  raw.forEach((item, index) => {
    const at = `sections[${index}]`;
    if (!isRecord(item)) { ctx.error(at, '必须是对象'); return; }
    checkKeys(item, ['id', 'parent', 'label', 'position', 'sectionLine'], at, ctx);
    const id = nonEmptyString(item.id, `${at}.id`, ctx, 80);
    if (!ID_PATTERN.test(id)) ctx.error(`${at}.id`, '只能由字母、数字、下划线组成，且不能以数字开头');
    if (viewIds.has(id)) ctx.error(`${at}.id`, 'id 重复');
    viewIds.add(id);
    const parent = nonEmptyString(item.parent, `${at}.parent`, ctx, 80);
    if (!viewIds.has(parent)) ctx.error(`${at}.parent`, '必须是前面声明的视图 id');
    const label = nonEmptyString(item.label, `${at}.label`, ctx, 40);
    const sectionLine = item.sectionLine;
    if (!Array.isArray(sectionLine) || sectionLine.length !== 4) {
      ctx.error(`${at}.sectionLine`, '必须是四个数的数组 [x1,y1,x2,y2]');
    }
    result.push({
      id,
      parent,
      label,
      position: point2(item.position, `${at}.position`, ctx),
      sectionLine: Array.isArray(sectionLine) && sectionLine.length === 4
        ? sectionLine.map((value, i) => finiteNumber(value, `${at}.sectionLine[${i}]`, ctx))
        : [0, 0, 0, 0],
    });
  });
  return result;
}

function validateDrawingDimensions(raw, viewIds, ctx) {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) { ctx.error('dimensions', '必须是数组'); return []; }
  const result = [];
  raw.forEach((item, index) => {
    const at = `dimensions[${index}]`;
    if (!isRecord(item)) { ctx.error(at, '必须是对象'); return; }
    const kind = item.kind;
    if (kind !== 'linear' && kind !== 'diameter') {
      ctx.error(`${at}.kind`, '只能是 linear 或 diameter');
      return;
    }
    if (kind === 'linear') {
      checkKeys(item, ['kind', 'p0', 'p1', 'p3', 'p4', 'textPoint', 'value', 'angle', 'textHeight', 'text'], at, ctx);
      result.push({
        kind,
        p0: point23(item.p0, `${at}.p0`, ctx),
        p1: point23(item.p1, `${at}.p1`, ctx),
        p3: point23(item.p3, `${at}.p3`, ctx),
        p4: point23(item.p4, `${at}.p4`, ctx),
        textPoint: point23(item.textPoint, `${at}.textPoint`, ctx),
        value: positiveNumber(item.value, `${at}.value`, ctx),
        angle: item.angle === undefined ? 0 : finiteNumber(item.angle, `${at}.angle`, ctx),
        textHeight: item.textHeight === undefined ? 3.5 : positiveNumber(item.textHeight, `${at}.textHeight`, ctx),
        text: typeof item.text === 'string' ? item.text : undefined,
      });
    } else {
      checkKeys(item, ['kind', 'center', 'radius', 'textPoint', 'value', 'textHeight', 'text'], at, ctx);
      result.push({
        kind,
        center: point23(item.center, `${at}.center`, ctx),
        radius: positiveNumber(item.radius, `${at}.radius`, ctx),
        textPoint: point23(item.textPoint, `${at}.textPoint`, ctx),
        value: positiveNumber(item.value, `${at}.value`, ctx),
        textHeight: item.textHeight === undefined ? 3.5 : positiveNumber(item.textHeight, `${at}.textHeight`, ctx),
        text: typeof item.text === 'string' ? item.text : undefined,
      });
    }
  });
  return result;
}

function validateDrawingNotes(raw, ctx) {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) { ctx.error('notes', '必须是数组'); return []; }
  const result = [];
  raw.forEach((item, index) => {
    const at = `notes[${index}]`;
    if (!isRecord(item)) { ctx.error(at, '必须是对象'); return; }
    checkKeys(item, ['text', 'point', 'height', 'font'], at, ctx);
    result.push({
      text: nonEmptyString(item.text, `${at}.text`, ctx, 1000),
      point: point2(item.point, `${at}.point`, ctx),
      height: item.height === undefined ? 3.5 : positiveNumber(item.height, `${at}.height`, ctx),
      font: typeof item.font === 'string' && item.font ? item.font : undefined,
    });
  });
  return result;
}

function validateDrawingBom(raw, viewIds, ctx) {
  if (!isRecord(raw)) { ctx.error('bom', '必须是对象'); return null; }
  checkKeys(raw, ['view', 'tableTemplate', 'position', 'rows'], 'bom', ctx);
  const view = nonEmptyString(raw.view, 'bom.view', ctx, 80);
  if (!viewIds.has(view)) ctx.error('bom.view', '必须是已声明的视图 id');
  const rows = [];
  if (!Array.isArray(raw.rows)) ctx.error('bom.rows', '必须是数组');
  else raw.rows.forEach((row, index) => {
    const at = `bom.rows[${index}]`;
    if (!isRecord(row)) { ctx.error(at, '必须是对象'); return; }
    checkKeys(row, ['code', 'name', 'material', 'unitMass', 'totalMass', 'remark'], at, ctx);
    const normalizedRow = {};
    for (const key of ['code', 'name', 'material', 'unitMass', 'totalMass', 'remark']) {
      if (row[key] !== undefined && typeof row[key] !== 'string') ctx.error(`${at}.${key}`, '必须是字符串');
      normalizedRow[key] = typeof row[key] === 'string' ? row[key] : '';
    }
    rows.push(normalizedRow);
  });
  return {
    view,
    tableTemplate: nonEmptyString(raw.tableTemplate, 'bom.tableTemplate', ctx, 300),
    position: point2(raw.position, 'bom.position', ctx),
    rows,
  };
}

function validateDrawingTitleBlock(raw, ctx) {
  if (!isRecord(raw)) { ctx.error('titleBlock', '必须是对象'); return null; }
  checkKeys(raw, ['name', 'drawingNumber', 'mass', 'scale', 'unitName', 'sheetCount'], 'titleBlock', ctx);
  return {
    name: nonEmptyString(raw.name, 'titleBlock.name', ctx, 100),
    drawingNumber: nonEmptyString(raw.drawingNumber, 'titleBlock.drawingNumber', ctx, 40),
    mass: positiveNumber(raw.mass, 'titleBlock.mass', ctx),
    scale: nonEmptyString(raw.scale, 'titleBlock.scale', ctx, 20),
    unitName: typeof raw.unitName === 'string' ? raw.unitName : '（单位名称）',
    sheetCount: String(raw.sheetCount ?? '1'),
  };
}

function validateDrawingCenterlines(raw, ctx) {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) { ctx.error('centerlines', '必须是数组'); return []; }
  return raw.map((item, index) => {
    const at = `centerlines[${index}]`;
    if (!isRecord(item)) {
      ctx.error(at, '必须是对象');
      return { from: [0, 0], to: [0, 0] };
    }
    checkKeys(item, ['from', 'to'], at, ctx);
    return {
      from: point2(item.from, `${at}.from`, ctx),
      to: point2(item.to, `${at}.to`, ctx),
    };
  });
}

function validateDrawingChecks(value, ctx) {
  if (!isRecord(value)) { ctx.error('checks', '必须是对象'); return {}; }
  checkKeys(value, ['viewCount', 'sectionCount', 'bomRows', 'balloonCount', 'dimensionCount', 'noteCount'], 'checks', ctx);
  const result = {};
  let hasCheck = false;
  for (const key of ['viewCount', 'sectionCount', 'bomRows', 'balloonCount', 'dimensionCount', 'noteCount']) {
    if (value[key] === undefined) continue;
    const count = integer(value[key], `checks.${key}`, ctx);
    if (count < 0) ctx.error(`checks.${key}`, '不能小于 0');
    result[key] = count;
    hasCheck = true;
  }
  if (!hasCheck) ctx.error('checks', '至少给一个视图/尺寸/BOM/序号/注释数量检查');
  return result;
}

function validateDrawing(raw, ctx) {
  if (raw.features !== undefined) ctx.error('features', '工程图配方不支持 features');
  if (raw.components !== undefined) ctx.error('components', '工程图配方不支持 components');
  if (raw.mates !== undefined) ctx.error('mates', '工程图配方不支持 mates');
  const source = nonEmptyString(raw.source, 'source', ctx, 500);
  const template = nonEmptyString(raw.template, 'template', ctx, 500);
  const views = validateDrawingViews(raw.views, ctx);
  const viewIds = views.ids || new Set();
  const viewList = views.views || [];
  const sections = validateDrawingSections(raw.sections, viewIds, ctx);
  const dimensions = validateDrawingDimensions(raw.dimensions, viewIds, ctx);
  const notes = validateDrawingNotes(raw.notes, ctx);
  const bom = validateDrawingBom(raw.bom, viewIds, ctx);
  if (!isRecord(raw.balloons)) ctx.error('balloons', '必须是对象');
  else {
    checkKeys(raw.balloons, ['view', 'positions'], 'balloons', ctx);
    if (!viewIds.has(raw.balloons.view)) ctx.error('balloons.view', '必须是已声明的视图 id');
    if (raw.balloons.positions !== undefined) {
      if (!isRecord(raw.balloons.positions)) ctx.error('balloons.positions', '必须是对象');
      else {
        for (const [key, value] of Object.entries(raw.balloons.positions)) {
          if (!/^\d+$/.test(key)) ctx.error(`balloons.positions.${key}`, '键必须是序号数字');
          point2(value, `balloons.positions.${key}`, ctx);
        }
      }
    }
  }
  const titleBlock = validateDrawingTitleBlock(raw.titleBlock, ctx);
  const centerlines = validateDrawingCenterlines(raw.centerlines, ctx);
  const leaderLines = validateDrawingCenterlines(raw.leaderLines, ctx);
  let projectionSymbol = null;
  if (raw.projectionSymbol !== undefined) {
    if (!isRecord(raw.projectionSymbol)) ctx.error('projectionSymbol', '必须是对象');
    else {
      checkKeys(raw.projectionSymbol, ['center'], 'projectionSymbol', ctx);
      projectionSymbol = { center: point2(raw.projectionSymbol.center, 'projectionSymbol.center', ctx) };
    }
  }
  return {
    source,
    template,
    views: viewList,
    sections,
    dimensions,
    notes,
    bom,
    balloons: {
      view: raw.balloons?.view || '',
      positions: raw.balloons?.positions && isRecord(raw.balloons.positions)
        ? Object.fromEntries(Object.entries(raw.balloons.positions).map(([key, value]) => [key, point2(value, `balloons.positions.${key}`, ctx)]))
        : {},
    },
    titleBlock,
    projectionSymbol,
    centerlines,
    leaderLines,
  };
}

function validateChecks(value, ctx) {
  if (ctx.kind === 'drawing') return validateDrawingChecks(value, ctx);
  if (ctx.kind === 'assembly') return validateAssemblyChecks(value, ctx);
  if (value === undefined) {
    ctx.error('checks', '至少给 bodyCount、bbox 或 volume 之一，作为建完后的检查');
    return {};
  }
  if (!isRecord(value)) {
    ctx.error('checks', '必须是对象');
    return {};
  }
  checkKeys(value, ['bodyCount', 'bbox', 'bboxTolerance', 'volume', 'volumeTolerance'], 'checks', ctx);
  const result = {};
  let hasCheck = false;
  if (value.bodyCount !== undefined) {
    const count = integer(value.bodyCount, 'checks.bodyCount', ctx);
    if (count < 1) ctx.error('checks.bodyCount', '必须大于等于 1');
    result.bodyCount = count;
    hasCheck = true;
  }
  if (value.bbox !== undefined) {
    if (!isRecord(value.bbox)) ctx.error('checks.bbox', '必须是 { min, max }');
    else {
      checkKeys(value.bbox, ['min', 'max'], 'checks.bbox', ctx);
      const min = point3(value.bbox.min, 'checks.bbox.min', ctx);
      const max = point3(value.bbox.max, 'checks.bbox.max', ctx);
      for (let i = 0; i < 3; i += 1) {
        if (min[i] > max[i]) ctx.error('checks.bbox', `第 ${i + 1} 个方向 min 不能大于 max`);
      }
      result.bbox = { min, max };
      hasCheck = true;
    }
  }
  if (value.bboxTolerance !== undefined) {
    const tolerance = finiteNumber(value.bboxTolerance, 'checks.bboxTolerance', ctx);
    if (tolerance < 0) ctx.error('checks.bboxTolerance', '不能小于 0');
    result.bboxTolerance = tolerance;
  }
  if (value.volume !== undefined) {
    result.volume = positiveRef(value.volume, 'checks.volume', ctx);
    hasCheck = true;
  }
  if (value.volumeTolerance !== undefined) {
    const tolerance = positiveRef(value.volumeTolerance, 'checks.volumeTolerance', ctx);
    if (tolerance > 1) ctx.error('checks.volumeTolerance', '是相对容差，不能大于 1');
    result.volumeTolerance = tolerance;
  }
  if (!hasCheck) ctx.error('checks', '至少给 bodyCount、bbox 或 volume 之一，作为建完后的检查');
  if (result.bbox !== undefined && result.bboxTolerance === undefined) result.bboxTolerance = 0.1;
  if (result.volume !== undefined && result.volumeTolerance === undefined) result.volumeTolerance = 0.01;
  return result;
}

function validateOutputs(value, ctx) {
  const defaults = ctx.kind === 'assembly' ? ['step'] : ctx.kind === 'drawing' ? ['pdf', 'dwg'] : ['step', 'stl', 'pdf'];
  if (value === undefined) return { formats: defaults, overwrite: false };
  if (!isRecord(value)) {
    ctx.error('outputs', '必须是对象');
    return { formats: defaults, overwrite: false };
  }
  checkKeys(value, ['formats', 'overwrite'], 'outputs', ctx);
  let formats = defaults;
  if (value.formats !== undefined) {
    if (!Array.isArray(value.formats)) ctx.error('outputs.formats', '必须是数组');
    else {
      formats = [];
      for (const format of value.formats) {
        if (!FORMATS.has(format)) ctx.error('outputs.formats', `不支持格式 ${JSON.stringify(format)}`);
        else if (ctx.kind === 'assembly' && format !== 'step') ctx.error('outputs.formats', 'v3 装配体暂时只支持 step（原生 SLDASM 和 PNG 总会生成）');
        else if (ctx.kind === 'drawing' && format !== 'pdf' && format !== 'dwg') ctx.error('outputs.formats', '工程图只支持 pdf 和 dwg（原生 SLDDRW 和 PNG 总会生成）');
        else if (!formats.includes(format)) formats.push(format);
      }
    }
  }
  const overwrite = value.overwrite === undefined
    ? false
    : boolean(value.overwrite, 'outputs.overwrite', ctx);
  return { formats, overwrite };
}

function featureSummary(feature, labels) {
  const planeOf = (item) => {
    if (item.plane.datum) return labels.get(item.plane.datum) || item.plane.datum;
    return `${item.plane.base}${item.plane.offset === 0 ? '' : ` 偏移 ${item.plane.offset} mm`}`;
  };
  const refName = (id) => labels.get(id) || id;
  switch (feature.kind) {
    case 'extrude': {
      const plane = planeOf(feature);
      const action = feature.operation === 'boss' ? '拉伸凸台' : '拉伸切除';
      const how = feature.through ? '贯穿' : `深 ${feature.depth} mm`;
      return `${action}（${plane}，${feature.profile.type}，${how}${feature.direction === 'symmetric' ? '，两侧对称' : feature.direction === 'reverse' ? '，反向' : ''}）`;
    }
    case 'revolve': {
      const plane = planeOf(feature);
      const action = feature.operation === 'boss' ? '旋转凸台' : '旋转切除';
      return `${action}（${plane}，绕 ${feature.axis?.direction} 方向 ${feature.axis?.position} 位置的轴，${feature.angle}°）`;
    }
    case 'hole': {
      const plane = planeOf(feature);
      const how = feature.through ? '通孔' : `盲孔深 ${feature.depth} mm`;
      return `Ø${feature.diameter} ${how} × ${feature.positions.length}（${plane}）`;
    }
    case 'fillet': {
      const selector = feature.edges?.circular
        ? `圆边${feature.edges.diameter ? ` Ø${feature.edges.diameter}` : ''}`
        : `沿 ${feature.edges?.direction} 的边`;
      return `R${feature.radius} 圆角（${feature.edges?.feature ? `${refName(feature.edges.feature)} 的` : ''}${selector}${feature.edges?.expect ? `，${feature.edges.expect} 条` : ''}）`;
    }
    case 'pattern_linear':
      return `线性阵列 ${feature.features.map(refName).join('、')} × ${feature.count}，沿 ${feature.direction}，间距 ${feature.spacing} mm`;
    case 'pattern_circular':
      return `圆周阵列 ${feature.features.map(refName).join('、')} × ${feature.count}，绕 ${feature.axis} 轴（经原点）`;
    default:
      return feature.kind;
  }
}

function mateRefSummary(ref) {
  if (ref.plane) return `参考平面「${ref.plane}」`;
  if (ref.face) {
    return `法向 [${ref.face.normal.join(',')}]、点 [${ref.face.point.join(',')}] 的平面`;
  }
  if (ref.circularEdge) {
    const center = ref.circularEdge.center ? `，中心 [${ref.circularEdge.center.join(',')}]` : '';
    return `Ø${ref.circularEdge.diameter} 圆边${center}`;
  }
  if (ref.cylindricalFace) {
    const center = ref.cylindricalFace.center ? `，轴心 [${ref.cylindricalFace.center.join(',')}]` : '';
    return `Ø${ref.cylindricalFace.diameter} 圆柱面${center}`;
  }
  return '未知引用';
}

function mateSummary(mate) {
  const type = mate.type === 'coincident'
    ? '重合'
    : mate.type === 'concentric' ? '同轴' : `距离 ${mate.distance} mm`;
  const align = mate.align === 'antialigned' ? '，反向对齐' : '';
  return `${type}（${mateRefSummary(mate.refs[0])} ↔ ${mateRefSummary(mate.refs[1])}${align}）`;
}

function buildAssemblySummary(recipe, normalized, target) {
  const lines = [];
  lines.push(`装配体：${recipe.name}（${recipe.units}）`);
  lines.push(`说明：${recipe.summary}`);
  if (recipe.assumptions.length > 0) {
    lines.push('假设与限制：');
    for (const item of recipe.assumptions) lines.push(`- ${item}`);
  }
  const params = Object.entries(recipe.parameters);
  if (params.length > 0) {
    lines.push(`参数：${params.map(([key, value]) => `${key}=${value}`).join('，')}`);
  }
  lines.push('装配组件：');
  recipe.components.forEach((component, index) => {
    lines.push(`${index + 1}. ${component.label} — ${component.file}${component.fixed ? '（固定）' : ''}${component.position ? `，初始位置 [${component.position.join(',')}] mm` : ''}`);
  });
  if (recipe.mates.length === 0) {
    lines.push('装配配合：无');
  } else {
    lines.push('装配配合：');
    recipe.mates.forEach((mate, index) => {
      lines.push(`${index + 1}. ${mate.label} — ${mateSummary(mate)}`);
    });
  }
  const check = normalized.checks;
  const checkParts = [];
  if (check.componentCount !== undefined) checkParts.push(`顶层组件 ${check.componentCount} 个`);
  if (check.mateCount !== undefined) checkParts.push(`配合 ${check.mateCount} 条`);
  if (check.bbox) {
    checkParts.push(`包围盒 ${check.bbox.min.join(',')} 到 ${check.bbox.max.join(',')} mm（容差 ${check.bboxTolerance}）`);
  }
  lines.push(`装配后检查：${checkParts.join('；')}`);
  const formats = ['SLDASM', ...normalized.outputs.formats.map((item) => item.toUpperCase()), 'PNG'];
  lines.push(`输出：${target}（${formats.join(' / ')}），${normalized.outputs.overwrite ? '允许覆盖同名输出' : '不覆盖已有输出'}`);
  lines.push('SolidWorks 中只新建这个装配体；组件只读，不会修改已有零件文件。');
  return lines.join('\n');
}

function buildDrawingSummary(recipe, normalized, target) {
  const lines = [];
  lines.push(`工程图：${recipe.name}（${recipe.units}）`);
  lines.push(`说明：${recipe.summary}`);
  if (recipe.assumptions.length > 0) {
    lines.push('假设与限制：');
    for (const item of recipe.assumptions) lines.push(`- ${item}`);
  }
  lines.push(`源装配体：${normalized.source}`);
  lines.push(`工程图模板：${normalized.template}`);
  lines.push('视图：');
  normalized.views.forEach((view, index) => {
    lines.push(`${index + 1}. ${view.id} — ${view.orientation}，位置 [${view.position.join(',')}] mm${view.label ? `，标签 ${view.label}` : ''}`);
  });
  if (normalized.sections.length > 0) {
    lines.push('剖视图：');
    normalized.sections.forEach((section, index) => {
      lines.push(`${index + 1}. ${section.label} — 从 ${section.parent} 剖切，位置 [${section.position.join(',')}] mm`);
    });
  }
  lines.push(`尺寸：${normalized.dimensions.length} 个；注释：${normalized.notes.length} 条；BOM：${normalized.bom.rows.length} 行；零件序号：${normalized.balloons.view}`);
  lines.push(`标题栏：名称 ${normalized.titleBlock.name}，图号 ${normalized.titleBlock.drawingNumber}，质量 ${normalized.titleBlock.mass}，比例 ${normalized.titleBlock.scale}`);
  const check = normalized.checks;
  const checkParts = [];
  if (check.viewCount !== undefined) checkParts.push(`视图 ${check.viewCount} 个`);
  if (check.sectionCount !== undefined) checkParts.push(`剖视图 ${check.sectionCount} 个`);
  if (check.bomRows !== undefined) checkParts.push(`BOM ${check.bomRows} 行`);
  if (check.balloonCount !== undefined) checkParts.push(`序号 ${check.balloonCount} 个`);
  if (check.dimensionCount !== undefined) checkParts.push(`尺寸 ${check.dimensionCount} 个`);
  if (check.noteCount !== undefined) checkParts.push(`注释 ${check.noteCount} 条`);
  lines.push(`建完后检查：${checkParts.join('；')}`);
  const formats = ['SLDDRW', ...normalized.outputs.formats.map((item) => item.toUpperCase()), 'PNG'];
  lines.push(`输出：${target}（${formats.join(' / ')}），${normalized.outputs.overwrite ? '允许覆盖同名输出' : '不覆盖已有输出'}`);
  lines.push('SolidWorks 中只新建这份工程图；不修改源装配体和零件。');
  return lines.join('\n');
}

function buildSummary(recipe, normalized, target) {
  if (normalized.kind === 'assembly') return buildAssemblySummary(recipe, normalized, target);
  if (normalized.kind === 'drawing') return buildDrawingSummary(recipe, normalized, target);
  const lines = [];
  lines.push(`零件：${recipe.name}（${recipe.units}）`);
  lines.push(`说明：${recipe.summary}`);
  if (recipe.assumptions.length > 0) {
    lines.push('假设与限制：');
    for (const item of recipe.assumptions) lines.push(`- ${item}`);
  }
  const params = Object.entries(recipe.parameters);
  if (params.length > 0) {
    lines.push(`参数：${params.map(([key, value]) => `${key}=${value}`).join('，')}`);
  }
  if (recipe.planes.length > 0) {
    lines.push('自定义基准面：');
    for (const plane of recipe.planes) {
      lines.push(`- ${plane.label}（原点 ${plane.origin.join(',')}；u ${plane.u.join(',')}；v ${plane.v.join(',')}；法向 u×v，mm）`);
    }
  }
  lines.push('建模步骤：');
  const labels = new Map([
    ...recipe.planes.map((plane) => [plane.id, plane.label]),
    ...recipe.features.map((feature) => [feature.id, feature.label]),
  ]);
  recipe.features.forEach((feature, index) => {
    lines.push(`${index + 1}. ${feature.label} — ${featureSummary(feature, labels)}`);
  });
  const check = normalized.checks;
  const checkParts = [];
  if (check.bodyCount !== undefined) checkParts.push(`实体 ${check.bodyCount} 个`);
  if (check.bbox) {
    checkParts.push(`包围盒 ${check.bbox.min.join(',')} 到 ${check.bbox.max.join(',')} mm（容差 ${check.bboxTolerance}）`);
  }
  if (check.volume !== undefined) {
    checkParts.push(`体积约 ${check.volume} mm³（容差 ${Math.round(check.volumeTolerance * 100)}%）`);
  }
  lines.push(`建完后检查：${checkParts.join('；')}`);
  const formats = ['SLDPRT', ...normalized.outputs.formats.map((item) => item.toUpperCase()), 'PNG'];
  lines.push(`输出：${target}（${formats.join(' / ') }），${normalized.outputs.overwrite ? '允许覆盖同名输出' : '不覆盖已有文件'}`);
  lines.push('SolidWorks 中只新建这个零件；不会打开或修改已有文档。');
  return lines.join('\n');
}

export function parseRecipeText(text, options = {}) {
  let raw;
  try {
    raw = JSON.parse(text.replace(/^\uFEFF/, ''));
  } catch (error) {
    throw new RecipeError([`JSON 解析失败：${error.message}`]);
  }
  return parseRecipe(raw, { ...options, rawText: text });
}

export function parseRecipe(raw, options = {}) {
  if (!isRecord(raw)) throw new RecipeError(['顶层必须是 JSON 对象']);
  const requestedType = raw.type === undefined ? 'part' : raw.type;
  const kind = RECIPE_TYPES.has(requestedType) ? requestedType : 'part';
  const ctx = {
    issues: [],
    kind,
    parameters: {},
    featureIds: new Set(),
    featureLabels: new Set(),
    planeIds: new Set(),
    componentIds: new Set(),
    mateIds: new Set(),
    assemblyLabels: new Set(),
    copyCounter: 0,
    error(where, message) {
      this.issues.push(`${where}: ${message}`);
    },
  };
  const allowedTop = [
    'schema', 'type', 'name', 'units', 'summary', 'assumptions', 'parameters',
    'planes', 'features', 'components', 'mates', 'checks', 'outputs',
    'source', 'template', 'views', 'sections', 'dimensions', 'notes', 'bom', 'balloons', 'titleBlock', 'projectionSymbol', 'centerlines', 'leaderLines',
  ];
  checkKeys(raw, allowedTop, '', ctx);
  if (raw.schema !== 1) ctx.error('schema', '必须是 1');
  if (!RECIPE_TYPES.has(requestedType)) ctx.error('type', '只能是 part、assembly 或 drawing');
  const name = validateRecipeName(raw.name, ctx);
  const units = raw.units === undefined ? 'mm' : validateUnit(raw.units, 'units', ctx);
  if (typeof raw.summary !== 'string' || raw.summary.trim() === '') ctx.error('summary', '请写一句给人看的方案说明');
  const summary = typeof raw.summary === 'string' ? raw.summary.trim().slice(0, 2000) : '';

  const assumptions = [];
  if (raw.assumptions !== undefined) {
    if (!Array.isArray(raw.assumptions)) ctx.error('assumptions', '必须是字符串数组');
    else {
      raw.assumptions.forEach((item, index) => {
        if (typeof item !== 'string' || item.trim() === '') ctx.error(`assumptions[${index}]`, '必须是非空字符串');
        else assumptions.push(item.trim().slice(0, 500));
      });
    }
  }

  if (raw.parameters !== undefined) {
    if (!isRecord(raw.parameters)) ctx.error('parameters', '必须是参数名到数字的对象');
    else {
      for (const [key, value] of Object.entries(raw.parameters)) {
        if (!PARAM_PATTERN.test(key)) ctx.error(`parameters.${key}`, '参数名只能由字母、数字、下划线组成，且不能以数字开头');
        else if (typeof value !== 'number' || !Number.isFinite(value)) ctx.error(`parameters.${key}`, '必须是有限数字');
        else ctx.parameters[key] = value;
      }
    }
  }

  let planes = [];
  let features = [];
  let components = [];
  let mates = [];
  let drawing = null;
  if (kind === 'assembly') {
    if (raw.features !== undefined) ctx.error('features', '装配体配方不支持 features；组件请写到 components');
    if (raw.planes !== undefined) ctx.error('planes', '装配体配方不支持 planes');
    components = validateAssemblyComponents(raw.components, ctx);
    mates = validateAssemblyMates(raw.mates, ctx);
  } else if (kind === 'drawing') {
    drawing = validateDrawing(raw, ctx);
  } else {
    if (raw.components !== undefined) ctx.error('components', '单件配方不支持 components；装配体请把 type 设为 assembly');
    if (raw.mates !== undefined) ctx.error('mates', '单件配方不支持 mates');
    planes = validateCustomPlanes(raw.planes, ctx);
    if (!Array.isArray(raw.features) || raw.features.length === 0) {
      ctx.error('features', '至少需要一个建模特征');
    }
    if (Array.isArray(raw.features)) {
      raw.features.forEach((item, index) => {
        const before = ctx.issues.length;
        const feature = validateFeature(item, `features[${index}]`, ctx.featureIds, ctx);
        if (feature && ctx.issues.length === before) {
          features.push(feature);
          ctx.featureIds.add(feature.id);
        }
      });
    }
  }

  const checks = validateChecks(raw.checks, ctx);
  const outputs = validateOutputs(raw.outputs, ctx);

  if (ctx.issues.length > 0) throw new RecipeError(ctx.issues);

  let recipe;
  let normalized;
  if (kind === 'drawing') {
    recipe = {
      schema: 1,
      type: 'drawing',
      kind: 'drawing',
      name,
      units,
      summary,
      assumptions,
      parameters: ctx.parameters,
      ...drawing,
      checks,
      outputs,
    };
    normalized = { ...recipe, planes: [], features: [] };
  } else if (kind === 'assembly') {
    recipe = {
      schema: 1,
      type: 'assembly',
      kind: 'assembly',
      name,
      units,
      summary,
      assumptions,
      parameters: ctx.parameters,
      components,
      mates,
      checks,
      outputs,
    };
    normalized = { ...recipe, planes: [], features: [] };
  } else {
    recipe = {
      schema: 1,
      type: 'part',
      kind: 'part',
      name,
      units,
      summary,
      assumptions,
      parameters: ctx.parameters,
      planes,
      features,
      checks,
      outputs,
    };
    normalized = { ...recipe, features };
  }
  const workspaceOutput = kind === 'drawing'
    ? (options.drawingOutputRoot ?? 'drawings')
    : (options.outputRoot ?? 'models');
  const target = `${workspaceOutput}/${name}`;
  return {
    recipe,
    normalized,
    summary: buildSummary(recipe, normalized, target),
    recipeHash: crypto.createHash('sha256').update(options.rawText ?? JSON.stringify(raw)).digest('hex'),
  };
}

export function validateRecipeObject(raw) {
  const parsed = parseRecipe(raw);
  return parsed.normalized;
}

export function evaluateChecks(normalized, metrics) {
  const checks = normalized.checks;
  const results = [];
  for (const key of ['viewCount', 'sectionCount', 'bomRows', 'balloonCount', 'dimensionCount', 'noteCount']) {
    if (checks[key] === undefined) continue;
    results.push({
      name: key,
      expected: checks[key],
      actual: metrics[key],
      pass: metrics[key] === checks[key],
    });
  }
  if (checks.componentCount !== undefined) {
    const actual = metrics.componentCount;
    results.push({
      name: 'componentCount',
      expected: checks.componentCount,
      actual,
      pass: actual === checks.componentCount,
    });
  }
  if (checks.mateCount !== undefined) {
    const actual = metrics.mateCount;
    results.push({
      name: 'mateCount',
      expected: checks.mateCount,
      actual,
      pass: actual === checks.mateCount,
    });
  }
  if (checks.bodyCount !== undefined) {
    const actual = metrics.bodyCount;
    results.push({
      name: 'bodyCount',
      expected: checks.bodyCount,
      actual,
      pass: actual === checks.bodyCount,
    });
  }
  if (checks.bbox) {
    const tolerance = checks.bboxTolerance;
    const axes = ['X', 'Y', 'Z'];
    let pass = true;
    const details = [];
    for (let i = 0; i < 3; i += 1) {
      const minOk = Math.abs(metrics.bbox.min[i] - checks.bbox.min[i]) <= tolerance;
      const maxOk = Math.abs(metrics.bbox.max[i] - checks.bbox.max[i]) <= tolerance;
      if (!minOk || !maxOk) pass = false;
      details.push({
        axis: axes[i],
        expectedMin: checks.bbox.min[i],
        actualMin: metrics.bbox.min[i],
        expectedMax: checks.bbox.max[i],
        actualMax: metrics.bbox.max[i],
      });
    }
    results.push({
      name: 'bbox',
      tolerance,
      pass,
      axes: details,
    });
  }
  if (checks.volume !== undefined) {
    const relative = Math.abs(metrics.volume - checks.volume) / checks.volume;
    results.push({
      name: 'volume',
      expected: checks.volume,
      actual: metrics.volume,
      relativeError: relative,
      tolerance: checks.volumeTolerance,
      pass: relative <= checks.volumeTolerance,
    });
  }
  return results;
}
