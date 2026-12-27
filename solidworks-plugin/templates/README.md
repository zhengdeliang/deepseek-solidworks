# 工程图模板与 BOM 表模板

这个目录放工程图配方使用的 `.drwdot` 和 `.sldbomtbt`。仓库根目录的 [drawings/壁装阅读灯转轴座装配图](<../../drawings/壁装阅读灯转轴座装配图/>) 是用它们生成的实例。

## 文件

- `GB_A3_GB_工程图.drwdot`：A3、GB 风格标题栏、第一角投影，用于 `type: "drawing"` 配方。标题栏里的名称、代号、比例、质量、单位名称等是占位文本，出图时由配方覆盖；`J-00` 等值来自配方，不用改模板。
- `GB_BOM_GB.sldbomtbt`：SolidWorks 中文版的标准材料明细表样式，原生列头为序号/代号/名称/数量/材料/单重/总重/备注；出图时按参考图覆盖成两行“单件/总计/质量”表头。
- `GB_TEMPLATE_LICENSE.txt`：上面 `.drwdot` 基础模板的来源许可证。

## 来源和改动

`GB_A3_GB_工程图.drwdot` 的基础来自 [123ww-wq/SW_GB_Drawing_Templates](https://github.com/123ww-wq/SW_GB_Drawing_Templates) 的 `GB-A3.DRWDOT`，原项目使用 MIT 许可证，许可证全文见 `GB_TEMPLATE_LICENSE.txt`。本仓库在此基础上：

- 保留了 GB 风格的标题栏、A3 图框和 GB 投影设置；
- 按老师《模板要求》设置了 A3/GB、MMGS、第一角投影、注释/尺寸/序号/视图文字格式、箭头、线间隙和若干标注偏好；
- 标题栏字段按 J-5 样例对齐，出图时由配方填入名称、图号、比例、质量和单位名称。

第一角投影符号由出图流程在标题栏右下方绘制（配方里的可选 `projectionSymbol`）；模板文件本身保留空白符号位，不在 `.drwdot` 里固化图形。

老师文档的逐条要求摘要见 [reference/壁装阅读灯/工程图要求/模板要求摘要.md](<../../reference/壁装阅读灯/工程图要求/模板要求摘要.md>)。

## BOM 表模板说明

`GB_BOM_GB.sldbomtbt` 是从本机 SolidWorks 2023 中文版的标准 BOM 模板复制来的表格样式，**不是**上面 MIT 项目的一部分，也不在 MIT 许可证覆盖范围内。它的版权属于原软件权利人；本仓库仅把它当作本机出图的表格格式资源使用，公开分发或商用前请自行确认 SolidWorks 许可证是否允许再分发。

如果换机器后这个文件打不开，可以在中文版 SolidWorks 的 `lang/chinese-simplified/gb-bom-material.sldbomtbt` 找到同名模板，或改用本机安装目录里的标准 BOM 模板，并在工程图配方里修改 `bom.tableTemplate` 的路径。

## 生成和检查

- `sw_plan` 会检查 `template`、`source` 和 `bom.tableTemplate` 是否存在。
- `sw_build` 先从 `.drwdot` 新建工程图，再插视图、剖面、尺寸、注释、BOM、序号和标题栏。
- `sw_export` 写出 `.SLDDRW`、PDF、DWG 和 PNG；可通过 `outputs.formats` 选择 PDF/DWG。
- 模板和标题栏的具体设置在 `solidworks-plugin/bridge/SwBridge.cs` 的 `ApplyTeacherDrawingSettings` 里，`sw_plan` 不需重复配置。
