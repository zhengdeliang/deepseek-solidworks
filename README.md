# DeepSeek × SolidWorks

把自然语言或工程图变成一份可核对的建模方案，再通过 SolidWorks 官方 COM API，在本机新建零件、自动建模、检查并导出。这是 DeepSeek Harness（DSH）的 SolidWorks 插件，版本 **0.2.0**。

![锥形三通_近似](models/锥形三通_近似/锥形三通_近似.png)

## 能做什么

- 读对话和图片，把尺寸、假设和建模步骤整理成 JSON 配方；在 DSH 里由用户确认后才开始建。
- 新建单个零件，不打开或修改已有零件。
- 在前视、上视、右视基准面及其等距面上画草图，支持矩形、圆、圆弧、多边形和带圆弧的闭合轮廓。
- 拉伸凸台/切除、旋转凸台/切除、圆孔、恒定圆角、线性阵列、绕原点主轴的圆周阵列。
- **第二版新增**：用 `origin`、`u`、`v` 定义任意绝对基准面，在自定义基准面上画草图，并做拉伸/切除、圆孔和旋转；这能建斜支管、斜面上的法兰和孔。
- 建完检查特征错误、实体数、包围盒和体积；不通过就不导出最终文件。
- 保存 `.SLDPRT`，按方案导出 STEP、STL、第一角三视图 PDF 预览和 PNG 截图。

## 安装到 DSH

环境要求：

- Windows，SolidWorks 2021–2023 桌面版（需要有效许可证；插件会附着到正在运行的实例，必要时启动 SolidWorks）。
- DeepSeek Harness `>= 0.3.0-rc.2`。
- Node.js 18+（只用于跑仓库测试；插件运行时使用 DSH 自带的 Node）。
- .NET Framework 4.x 的 `csc.exe`（Windows 自带；插件首次使用时用 SolidWorks interop 编译辅助进程）。

步骤：

1. 复制本机配置模板，改成你机器上的 SolidWorks 可执行文件和模板路径：

   ```powershell
   Copy-Item solidworks-plugin\cordis.patch.example.yml solidworks-plugin\cordis.patch.yml
   ```

   `cordis.patch.yml` 是本机配置，仓库里故意不放（见 `.gitignore`）。

2. 在 DSH 的 **Plugins** 页面选择 **Add plugin**，选中本仓库的 `solidworks-plugin` 目录；或者用 `plugin_manager` 的 `install_bundle`，`target` 填 `solidworks-plugin` 目录的绝对路径。包名是 `@local/solidworks-harness`。
3. 启用插件。它是 Host-only 插件，没有独立页面；会话里会多出 `sw_status`、`sw_plan`、`sw_build`、`sw_inspect`、`sw_export` 五个工具。
4. 第一次用先调 `sw_status`，确认 SolidWorks、模板和辅助进程都能找到。

> 如果确认卡没有出现，先检查当前会话的提问/审批提示是否关闭；没有确认，方案不会进入建模。

## 在对话里怎么用

直接说清楚要做什么，例如：

> 用 SolidWorks 做一个 100×60×10 的板，中心一个 Ø20 通孔，四个角 R5。

也可以贴有尺寸的图、手绘草图或模型截图。流程：

1. 模型列出读到的尺寸、缺失项和假设；不确定的地方先问。
2. 模型写 JSON 配方，弹出确认卡，列出零件名、每一步、假设、检查项和输出文件。此时不会改 SolidWorks。
3. 点「批准执行」后，插件新建零件并自动建模；改尺寸或加特征要重新确认。
4. 建完检查实体数、包围盒和体积；通过后保存 `.SLDPRT`，导出 STEP、STL、PDF 和 PNG。

配方格式和坐标约定见 [RECIPE.md](solidworks-plugin/docs/RECIPE.md)；插件能力和限制见 [DETAIL.md](solidworks-plugin/docs/DETAIL.md)（[English](solidworks-plugin/docs/DETAIL.en.md)）。

## 示例

- [底板_100x60 配方](solidworks-plugin/examples/plate.json)：100×60×10 板 + Ø20 通孔 + 四角 R5。
- [斜面试件配方](solidworks-plugin/examples/inclined_boss.json)：用 45° 自定义基准面在底板上建斜凸台。
- [健身车脚踏曲柄](models/健身车脚踏曲柄/检查记录.md)：中文特征树，12 个特征；装配图按单实体近似。
- [锥形壳体_主体](models/锥形壳体_主体/检查记录.md)：只有主锥壳的部分建模，用于对照。
- [锥形三通_近似](models/锥形三通_近似/检查记录.md)：修正后的斜支管法兰件；支管约 70°、法兰端面 X≈44、Ø40+R10 双耳凸包、根部壁厚 12、法兰厚 8；包围盒和体积检查通过。
- `models/agent_plate_100x60`：早期英文命名的底板示例。

每个 `models/<零件名>/` 里有 `.SLDPRT`、STEP、STL、PDF、PNG 和中文检查记录；`plans/` 里是生成这些模型的配方。

## 仓库结构

```text
solidworks-plugin/      DSH 插件包：
  index.js              工具注册、方案状态和构建流程
  lib/                  配方校验、检查计算、辅助进程通信
  bridge/SwBridge.cs    SolidWorks COM 辅助进程
  docs/                 配方格式、能力说明
  examples/             示例配方
  cordis.patch.example.yml
tests/                  20 项 Node 单元测试
plans/                  真实模型的 JSON 配方
models/                 生成的零件、导出文件和检查记录
reference/              两张输入图纸
```

`.sw-harness/` 是 SolidWorks 检查点和临时工程图目录，`.scratch/` 是本地调试草稿，都不进 Git。

## 测试

```powershell
npm test
```

或在插件目录里跑 `npm test`。如果 PATH 里的 Node 太旧，用 DSH 自带的 Node 执行 `node --test tests/recipe.test.mjs tests/tools.test.mjs`。自动测试覆盖配方校验、中文命名、自定义基准面、选边/引用、路径越界、文件覆盖保护、方案与代理绑定和确认拒绝；不调用 SolidWorks。真实 SolidWorks 建模是手工/实机验收，记录在 `models/` 的检查记录里。

## 已知限制

- 不做装配体、工程图标注、修改已有文档、异型孔向导、抽壳、倒角、放样、扫描、曲面、钣金、焊件、仿真或 CAM。
- 不在已有模型的实体面上画草图；自定义基准面是配方里的绝对坐标，不是从模型面拾取的。
- 不做任意方向轴旋转；斜支管用“自定义基准面 + 垂直该面的拉伸/旋转”表达。
- PDF 是三视图预览，不是带尺寸和公差的正式工程图。
- 自动化测试和实机验收使用模拟批准走通工具链；确认卡的真实点击交互还没有完整人工验收。
- 图片读错、漏尺寸、把估算当实测都会导致错误模型；确认方案和看截图仍然重要。

## 参考图

`reference/` 下的图纸来自本次任务输入，仅用于示例；版权归原出处。
