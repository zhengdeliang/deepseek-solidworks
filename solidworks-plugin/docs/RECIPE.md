# 建模配方格式（schema 1）

`sw_plan` 读取当前会话工作区里的一个 JSON 文件，校验后把其中内容展示给用户确认。只有用户批准，才会得到一个 `plan_id`；`sw_build` 只执行这份已经固定下来的配方。

写配方前先确定所有尺寸。缺失或不确定的尺寸先问用户；只能估算时，把估算值写进 `assumptions`，并在最后仍由用户在方案确认卡里看到它。不要把估算值当成测量值。

示例：插件目录下的 `examples/plate.json`；第三版装配体示例见仓库根目录的 `plans/健身车脚踏曲柄装配.json`；第四版工程图示例见 `plans/壁装阅读灯转轴座装配图.json`。

## 顶层字段

```json
{
  "schema": 1,
  "type": "part",
  "name": "底板_100x60",
  "units": "mm",
  "summary": "给人看的一句话",
  "assumptions": ["这里写假设"],
  "parameters": { "width": 100 },
  "planes": [],
  "features": [],
  "checks": {},
  "outputs": {}
}
```

- `schema` 必须是 `1`。
- `type` 可选，缺省或 `"part"` 表示单件配方，`"assembly"` 表示第三版装配体配方，`"drawing"` 表示第四版工程图配方。三种配方不能混用各自的字段。
- `name` 是零件名、SolidWorks 文档名和输出文件夹/文件名，最长 60 个字符。**没有特殊命名要求时默认用中文名**，例如 `底板_100x60`、`健身车脚踏曲柄`，不要用英文别名、英文缩写或拼音代替；用户明确指定了名字才按用户的。可以使用中文、字母、数字、空格和常见标点（包括全角括号 `（）`）；不能包含 Windows 文件名禁用字符 `< > : " / \ | ? *` 或控制字符，不能以点开头或结尾，也不能使用 `CON`、`NUL`、`COM1` 这类 Windows 保留设备名。
- `units` 目前只能是 `"mm"`。角度一律用度。
- `summary` 必填，写给用户看，确认卡会显示它。
- `assumptions` 是字符串数组，建议把比例估算、未注圆角、默认孔穿透等写清楚。
- `parameters` 是可选的对象，值必须是数字。特征里的数字字段可以写成 `"$width"` 引用参数，避免同一个尺寸到处重复。
- `planes` 是可选的自定义基准面数组；每个基准面用 `origin`、`u`、`v` 定义（见下面“自定义基准面”）。没有这个字段时行为与第一版一致。
- `features` 是建模步骤，至少一步，最大 50 步。
- `checks` 必须至少给 `bodyCount`、`bbox`、`volume` 中的一项。
- `outputs` 控制导出格式和是否允许覆盖已有文件。

## 装配体配方（第三版）

`type: "assembly"` 的配方只装配工作区里已有的 `.SLDPRT`，不新建、不修改零件。顶层用 `components` 和 `mates`，不用 `features`、`planes`：

```json
{
  "schema": 1,
  "type": "assembly",
  "name": "健身车脚踏曲柄装配",
  "units": "mm",
  "summary": "把已有的曲柄、滚珠套管和脚踏轴装起来",
  "assumptions": ["配合按装配图 I-3/I-4 推定"],
  "components": [
    {"id": "crank", "label": "曲柄体", "file": "reference/实验/曲柄.SLDPRT", "fixed": true},
    {"id": "sleeve", "label": "滚珠套管", "file": "reference/实验/滚筒.SLDPRT"},
    {"id": "pedal", "label": "脚踏轴", "file": "reference/实验/脚踏.SLDPRT"}
  ],
  "mates": [
    {
      "id": "pedal_bore",
      "label": "脚踏轴入曲柄孔",
      "type": "concentric",
      "refs": [
        {"component": "pedal", "cylindricalFace": {"diameter": 14, "center": [0, 0, 0], "area": 879.6459}},
        {"component": "crank", "cylindricalFace": {"diameter": 14, "center": [140, 0, 20], "area": 879.6459}}
      ]
    },
    {
      "id": "pedal_seat",
      "label": "脚踏轴台肩坐落",
      "type": "coincident",
      "align": "antialigned",
      "refs": [
        {"component": "pedal", "face": {"normal": [0, -1, 0], "point": [7, 20, 0], "area": 160.2212}},
        {"component": "crank", "face": {"normal": [0, 0, 1], "point": [140, 0, 20], "area": 552.9203}}
      ]
    }
  ],
  "checks": {"componentCount": 3, "mateCount": 2},
  "outputs": {"formats": ["step"], "overwrite": false}
}
```

- `components` 至少一个。`id` 是组件内部引用；`label` 是中文显示名，必须唯一；`file` 是工作区内的相对路径，扩展名必须是 `.SLDPRT`，不能写绝对路径或 `..`；`fixed` 可选，默认 false；`position` 可选，是组件在装配里的初始位置（mm）。`sw_plan` 会检查组件文件存在，`sw_build` 会把组件复制到输出目录的 `components/` 下再插入，避免改动原始零件文件。
- `mates` 是零条或多条配合，按数组顺序加入。支持：
  - `coincident`：两个 `plane` 或 `face` 引用，加可选 `align`（`aligned` 或 `antialigned`）和 `flip`。
  - `concentric`：两个 `circularEdge` 或两个 `cylindricalFace` 引用，加可选 `align` 和 `flip`。同轴让轴线对齐；要控制轴向位置时再配一个 `coincident` 或 `distance`。
  - `distance`：两个 `plane` 或 `face` 引用，加正的 `distance`（mm）；可选 `align` 和 `flip`。
- 配合引用必须带 `component`，并从下面四种引用里选一个：
  - `{"plane": "前视基准面"}`：零件里的参考平面名，和 `sw_inspect_part` 返回的 `referencePlanes` 对应。
  - `{"face": {"normal": [x, y, z], "point": [x, y, z], "area": 可选}}`：平面面；`normal` 用法向、`point` 用平面上一点（mm）、`area` 用 mm²，可选 `tolerance`/`areaTolerance`，默认 0.1。`normal` 必须是零件坐标系里的方向。
  - `{"circularEdge": {"diameter": 14, "center": [x, y, z], "axis": [x, y, z]}}`：圆边；按直径、中心/轴筛选，避免同直径多条边时歧义。
  - `{"cylindricalFace": {"diameter": 14, "center": [x, y, z], "axis": [x, y, z], "area": 879.6459}}`：圆柱面；按直径、轴心参考点/轴线、可选面积筛选。
- 引用必须唯一匹配；匹配不到或匹配到多个都会停止，不猜。几何坐标都是**零件局部坐标系**，不要写装配后的世界坐标。先用 `sw_inspect_part` 只读探测零件，取 `referencePlanes`、`planarFaces`、`circularEdges`、`cylindricalFaces` 里的值。该工具把文件复制到 `.sw-harness` 临时区再打开，不会修改原零件。
- 同轴/重合的 `align` 默认是 `aligned`。如果两件的局部 +Y 同向、但被选中的圆柱面轴向相反，`aligned` 可能把零件翻倒；这时用 `align: "antialigned"` 可以保持零件直立，再用端面重合定轴向。装配前先看 `sw_inspect_part` 返回的 `axis` 方向，别只看轴线平行。
- 装配检查用 `componentCount`（顶层组件数）、`mateCount`（已加配合数）和 `bbox`（所有组件合并的全局包围盒）；`bodyCount` 和 `volume` 是单件专用，装配配方里会报错。至少给一项检查。
- 装配配方的 `outputs.formats` 目前只允许 `step`；原生 `.SLDASM` 和 PNG 总是生成。装配体 PDF 预览和 STL 暂时不做。
- 装配体只做顶层组件，不做子装配、柔性组件、BOM、爆炸视图、干涉检查、运动/接触或正式工程图。组件必须已存在；不根据装配图新建零件。

## 工程图配方（第四版）

`type: "drawing"` 的配方只读取已存在的 `.SLDASM`，新建一份工程图，不新建或修改零件/装配体。顶层用 `source`、`template`、`views`、`sections`、`dimensions`、`notes`、`bom`、`balloons`、`titleBlock`，可选 `projectionSymbol`、`centerlines`：

```json
{
  "schema": 1,
  "type": "drawing",
  "name": "壁装阅读灯转轴座装配图",
  "units": "mm",
  "summary": "按 J-5 出 A3 装配图",
  "assumptions": ["尺寸坐标按 J-5"],
  "source": "models/壁装阅读灯转轴座装配/壁装阅读灯转轴座装配.SLDASM",
  "template": "solidworks-plugin/templates/GB_A3_GB_工程图.drwdot",
  "views": [
    {"id": "top", "orientation": "*Top", "label": "", "position": [100, 80]},
    {"id": "install", "orientation": "*Left", "label": "安装面视图", "position": [310, 210]}
  ],
  "sections": [
    {"id": "section", "parent": "top", "label": "A", "position": [100, 210], "sectionLine": [20, 80, 180, 80]}
  ],
  "dimensions": [
    {"kind": "linear", "p0": [43, 252], "p1": [139, 252], "p3": [43, 246], "p4": [139, 246],
     "textPoint": [91, 255], "value": 96, "angle": 0, "textHeight": 3.5}
  ],
  "notes": [{"text": "技术要求", "point": [250, 172], "height": 5}],
  "bom": {
    "view": "top",
    "tableTemplate": "solidworks-plugin/templates/GB_BOM_GB.sldbomtbt",
    "position": [225, 96],
    "rows": [{"code": " ", "name": "灯臂插轴", "material": "1060 铝合金", "unitMass": " ", "totalMass": " ", "remark": ""}]
  },
  "balloons": {"view": "section"},
  "titleBlock": {"name": "壁装阅读灯转轴座", "drawingNumber": "J-00", "mass": 0.308, "scale": "1:1", "unitName": "（单位名称）", "sheetCount": "1"},
  "projectionSymbol": {"center": [390, 9]},
  "centerlines": [
    {"from": [36, 80], "to": [166, 80]},
    {"from": [139, 52], "to": [139, 108]}
  ],
  "checks": {"viewCount": 3, "sectionCount": 1, "bomRows": 3, "balloonCount": 3, "dimensionCount": 9, "noteCount": 6},
  "outputs": {"formats": ["pdf", "dwg"], "overwrite": false}
}
```

- `source`、`template`、`bom.tableTemplate` 都是工作区内的相对路径；`sw_plan` 会检查文件存在和扩展名。`name` 同时用作输出目录/文件名，图名和标题栏名称可以不同。
- `views` 至少一个；`id` 用于后面引用，`orientation` 是 SolidWorks 视图方向（常用 `*Top`、`*Left`、`*Front`，中文环境自动回退到 `*上视` 等），`position` 是图纸左下角起算的 mm 坐标，`label` 可空。
- `sections` 是剖视图数组；`parent` 必须是已声明的视图 id；`sectionLine` 是图纸坐标 `[x1,y1,x2,y2]`（mm），`label: "A"` 会生成 A-A。
- `dimensions` 支持 `linear` 和 `diameter`。线性给 `p0/p1`（尺寸线两端）、`p3/p4`（尺寸界线参考点）、`textPoint`、`value`、`angle`（度）和 `textHeight`；直径给 `center`、`radius`、`textPoint`、`value`、`textHeight`。`text` 可覆盖显示文字（例如 `2×Ø7`）。尺寸是图纸上的非关联尺寸，由配方值决定，不读取模型自动尺寸。
- `notes` 是普通注释；`point` 用图纸坐标。`font` 可以给该条注释单独指定字体（例如配合文字用 `Arial` 显示 `Ø`）；不写时用文档的注释字体。
- `bom` 必须给 `view`、`tableTemplate`、`position` 和 `rows`；行顺序按 J-5 样例是表头在下、序号从下到上，所以在 `rows` 里按 BOM 序号 3→2→1 写。`code`/`unitMass`/`totalMass` 用单个空格可以留空。
- BOM 的数据行仍由 SolidWorks 材料明细表生成；本版的数据表头只支持一行，所以按 J-5 在 BOM 上方叠加一个两行自定义表头（`单重`/`总重` 在 `质量` 上方），并清空原生表头文字。BOM 的代号/单重/总重按 J-5 留空。
- `balloons.view` 是序号所在的视图；`sw_build` 用 SolidWorks 自动序号，按 BOM 序号编号。
- `titleBlock` 的 `mass` 是 kg；`unitName` 缺省为“（单位名称）”，`sheetCount` 缺省为“1”。标题栏的名称/图号/重量/比例/张数会被覆盖；旧的文件名链接会断开。
- `projectionSymbol.center` 可选；在本版默认 A3 标题栏右下角画第一角投影符号。模板、标题栏来源和许可见 `templates/README.md`。
- `centerlines` 是中心线/对称线数组，每条给图纸坐标 `from`、`to`；用中心线线型画在图纸上。视图没有自动中心线时由它补齐（如轴、孔的十字中心线和对称线）。
- 工程图检查用 `viewCount`、`sectionCount`、`bomRows`、`balloonCount`、`dimensionCount`、`noteCount`，至少给一项；全部通过才允许导出。
- 当前不支持多页、子装配、自动排列视图、自动加模型尺寸、手动拖拽后的持久化布局；配合文字是普通注释，不带引线。

## 坐标和方向约定

标准基准面是 `Front`、`Top`、`Right`。`offset` 沿该基准面的正法线方向，单位 mm：

| 基准面 | 基准面法线 | 配方里的 u 方向 | 配方里的 v 方向 |
|---|---|---|---|
| `Front` | +Z | +X | +Y |
| `Top` | +Y | +X | +Z |
| `Right` | +X | +Z | +Y |

草图上的二维点一律写成 `[u, v]`。辅助进程会自动换算到 SolidWorks 草图内部坐标。

拉伸的 `forward` 是沿基准面的正法线，`reverse` 相反。`symmetric` 表示以草图面为中面向两侧对称。

### 自定义基准面（第二版）

配方顶层可以加 `planes`：

```json
{
  "planes": [
    {
      "id": "branch_face",
      "label": "支管法兰面",
      "origin": [50, 50, 0],
      "u": [0, 0, 1],
      "v": [-0.70710678, 0.70710678, 0]
    }
  ]
}
```

- `origin`、`u`、`v` 都是模型坐标系里的 mm 值；`u` 和 `v` 必须是单位向量且互相垂直（容许 0.001 的数值误差）。
- 平面法向固定为 `u × v`。平面上的二维点 `[U, V]` 对应模型点 `origin + U*u + V*v`。这个基准面是绝对定位的，不依赖已有模型面或特征。
- 在特征里写 `"plane": {"datum": "branch_face"}` 即可使用。该基准面上能用拉伸凸台/切除、圆孔、旋转（轴仍是草图平面内的 u/v 方向）。
- 自定义基准面的 `forward` 沿 `u×v`，`reverse` 相反；辅助进程会自动处理 SolidWorks 草图法向和草图局部坐标系的差异。
- `label` 必填，是 SolidWorks 特征树里显示的基准面名；和特征显示名不能重复，基准面的 `id` 和特征 `id` 也不能重名。
- 实体包围盒只统计实体，不统计基准面和草图；但基准面和它的构造草图会留在特征树里，显示名也会按配方设置。

`through` 切除会贯穿两个方向，特别适合通孔。盲孔和盲槽必须给 `depth`，并用 `direction` 指定从草图面往哪边切。

## 轮廓

`profile` 支持四种：

```json
{"type": "rectangle", "center": [0, 0], "width": 100, "height": 60}
{"type": "circle", "center": [0, 0], "diameter": 20}
{"type": "polygon", "points": [[0, 0], [100, 0], [100, 60], [0, 60]]}
```

复杂轮廓用 `segments`，线段按顺序首尾相接，必须闭合：

```json
{
  "type": "segments",
  "items": [
    {"type": "line", "from": [0, 0], "to": [60, 0]},
    {"type": "arc", "center": [60, 10], "radius": 10,
     "startAngle": -90, "endAngle": 0, "clockwise": false},
    {"type": "line", "from": [70, 10], "to": [70, 40]},
    {"type": "line", "from": [70, 40], "to": [0, 40]},
    {"type": "line", "from": [0, 40], "to": [0, 0]}
  ]
}
```

圆弧的角度是度；`clockwise: false` 表示从起点往终点逆时针画，`true` 表示顺时针。整圆请用 `circle`，不要用起点终点重合的 `arc`。草图会自动尽量补全几何关系和驱动尺寸，`sw_inspect` 会报告约束状态；自动补全可能仍留下欠约束，这个状态不会阻止建模，但不要把它当成已经完全约束。

## 特征

每个特征都有：

- `label`：**必填**，SolidWorks 特征树里显示的名字。没有特殊要求时默认用中文，例如「左端凸台」「中心通孔」「四角圆角」；最长 40 个字符，同一配方里不能重复，不能包含 `@`。这样 SolidWorks 特征树和方案确认卡里看到的都是中文名。
- `id`：配方内部的引用名，后续特征用它引用前面的特征。只能由字母、数字、下划线组成，且不能以数字开头；保持英文即可，不会显示在 SolidWorks 特征树里。

### 拉伸凸台和切除

```json
{
  "id": "base",
  "label": "基板",
  "kind": "extrude",
  "operation": "boss",
  "plane": {"base": "Top", "offset": 0},
  "profile": {"type": "rectangle", "center": [0, 0], "width": 100, "height": 60},
  "depth": 10
}
```

- `operation` 是 `"boss"`（凸台）或 `"cut"`（切除）。
- 凸台必须给 `depth`；可给 `direction`: `forward`、`reverse`、`symmetric`。
- 切除用 `"through": true`（贯穿两侧），或给 `depth` 加 `direction`。两者只能选一个。
- 切除的 `forward` 沿基准面正法线，`reverse` 相反，和凸台一致；`through` 的方向无关。例如在 `Top` 平面的上表面（`offset: 10`）向下切盲槽，要写 `"direction": "reverse"`。
- 把 `"plane": {"base": "Top", "offset": 0}` 换成 `"plane": {"datum": "自定义基准面 id"}`，就能在同一套轮廓里用自定义基准面建凸台或切除；方向按 `u×v` 的正法线解释。

### 旋转凸台和切除

```json
{
  "id": "shaft",
  "label": "轴体",
  "kind": "revolve",
  "operation": "boss",
  "plane": {"base": "Front", "offset": 0},
  "profile": {"type": "rectangle", "center": [25, 15], "width": 50, "height": 30},
  "axis": {"direction": "v", "position": 0},
  "angle": 360
}
```

- `axis.direction` 是 `"u"` 或 `"v"`，`position` 是轴在另一个坐标方向上的位置。例如 `direction: "v"`、`position: 0` 表示 u=0 的竖轴。
- 轮廓必须全部在轴的一侧，不能跨过旋转轴。
- `angle` 默认 360，可设 0–360 度；`direction` 可设 `forward` 或 `reverse`。

### 圆孔

```json
{
  "id": "center_hole",
  "label": "中心孔",
  "kind": "hole",
  "plane": {"base": "Top", "offset": 0},
  "positions": [[0, 0], [30, 0]],
  "diameter": 20,
  "through": true
}
```

- `positions` 至少一个中心点，所有孔画在同一个草图里。
- 孔也可以建在自定义基准面上，`positions` 用该基准面的 `[U, V]` 坐标；在斜法兰上钻一组孔就是这种用法。
- `through: true` 表示两侧贯穿通孔；盲孔必须给 `depth`，`direction` 省略时是 `forward`（沿基准面正法线）。在 `Top` 平面的上表面（`offset: 10`）向下钻盲孔时，要写 `"direction": "reverse"`；在底面向上钻才是 `forward`。
- 这是简单的圆形拉伸切除，不是异型孔向导，不能做沉头孔、螺纹孔或孔标注。

### 圆角

```json
{
  "id": "corners",
  "label": "四角圆角",
  "kind": "fillet",
  "radius": 5,
  "edges": {
    "feature": "base",
    "direction": "Y",
    "expect": 4
  }
}
```

- 半径恒定，不支持变半径或面圆角。
- `edges` 必须给 `direction`（只选与该全局轴平行的直边）或 `circular: true`（只选圆边）其中一个，不能同时给。
- `edges.feature` 可选，限制在某个特征的结果体上找边；找不够时会退回当前所有实体。`edges.expect` 可选，实际数量不符合会停下，不硬做。
- `direction` 和 `expect` 是全局 X/Y/Z 方向，不是草图方向。

### 阵列

```json
{
  "id": "hole_array",
  "label": "孔的线性阵列",
  "kind": "pattern_linear",
  "features": ["center_hole"],
  "direction": "X",
  "count": 3,
  "spacing": 25
}
```

线性阵列沿全局 X/Y/Z 方向，`count` 至少 2，`spacing` 单位 mm。

```json
{
  "id": "bolt_ring",
  "label": "螺栓孔环",
  "kind": "pattern_circular",
  "features": ["bolt_hole"],
  "axis": "Z",
  "count": 6
}
```

圆周阵列绕经过原点的全局 X/Y/Z 轴，均匀排满 360°，`count` 至少 2。零件轮廓和种子特征必须围绕原点布置；不支持偏心轴或非整圈圆周阵列。要把孔排在一块平面上时，旋转轴必须垂直于这块平面：例如在 `Top` 平面（板厚沿 Y）上排孔，用 `axis: "Y"`，不要用 X 或 Z；用错轴会把孔转到侧面。

## 检查

```json
{
  "checks": {
    "bodyCount": 1,
    "bbox": {"min": [-50, 0, -30], "max": [50, 10, 30]},
    "bboxTolerance": 0.1,
    "volume": 56643.81,
    "volumeTolerance": 0.01
  }
}
```

- `bodyCount` 是实体数量。
- `bbox` 是所有实体合并后的全局包围盒（只算实体，不算基准面、构造草图和轴），min/max 各三个数，单位 mm；`bboxTolerance` 是每个端点的绝对容差，默认 0.1 mm。
- `volume` 是总体积，单位 mm³；`volumeTolerance` 是相对容差，默认 0.01（1%）。
- 装配体配方改用 `componentCount`、`mateCount` 和 `bbox`；不能写 `bodyCount`/`volume`。装配的 `bbox` 是所有组件合并后的包围盒。
- 建完后任何一项不通过，`sw_build` 会返回 `check_failed`，不会允许导出。
- 不写检查项等于没有验收；至少写一项。

可以参考公式算体积，也可以先只约束你确信的项（比如包围盒和实体数），不要编造不知道的体积。圆角会改变体积，按几何公式算；如果算不准，就省掉体积项，让 `sw_inspect` 回传实测值。

## 输出

```json
{
  "outputs": {
    "formats": ["step", "stl", "pdf"],
    "overwrite": false
  }
}
```

- `formats` 可包含 `step`、`stl`、`pdf`、`dwg`，但必须和配方类型匹配：单件可用 `step`/`stl`/`pdf`，装配体只能用 `step`，工程图只能用 `pdf`/`dwg`。`.SLDPRT`/`.SLDASM`/`.SLDDRW` 和 `.png` 截图总是生成。
- 装配体配方的 `formats` 只能包含 `step`；`.SLDASM` 和 `.png` 总是生成，装配体 STL/PDF 暂时不做。
- 单件/装配体文件写到 `<工作区>/<outputRoot>/<name>/`，缺省 `outputRoot` 是 `models`；工程图写到 `<工作区>/<drawingOutputRoot>/<name>/`，缺省 `drawingOutputRoot` 是 `drawings`。
- 默认不覆盖已有文件。确实要覆盖时，把 `overwrite` 设为 `true`，用户会在确认卡里看到这个提示。
- 单件/装配体的 PDF 是临时工程图生成的第一角三视图预览，没有尺寸标注、公差或标题栏填写；不是正式工程图。工程图的 PDF 才包含视图、尺寸、注释、BOM 和标题栏。

## 第四版仍不支持

- 单件：工程图标注、修改已有文档、异型孔向导、抽壳、倒角、放样、扫描、曲面、钣金、焊件、仿真、CAM、任意方向轴旋转，以及在已有模型实体面上画草图。第二版新增的是**自定义绝对基准面**，不是“点一个模型面就在上面画草图”。
- 装配体：只做顶层已有 `.SLDPRT` 的插入，加 `coincident`/`concentric`/`distance` 基础配合；不做子装配、柔性组件、BOM、爆炸视图、干涉检查、运动/接触；装配体建模流程不自动出图，也不根据装配图新建零件。
- 工程图：一页、一个装配体；视图/尺寸/注释按图纸坐标放置；不做多页、子装配、自动排列视图、自动加模型尺寸或手动拖拽后的持久化布局。配合文字目前是普通注释，不带引线；BOM 名称/材料/空列是单元格覆盖。

## 建模后检查

`sw_build` 返回后，用 `sw_inspect` 查看特征树、错误和草图约束状态；装配体则看组件、配合和包围盒。需要时可以截图给用户看。检查通过后用 `sw_export` 写最终文件，并让模型截图出现在对话里。失败时看错误里的步骤和 `last_checkpoint`，修方案要重新生成并让用户确认。装配体的组件错误会写成“第 N 条配合（显示名）失败”，方便定位。
