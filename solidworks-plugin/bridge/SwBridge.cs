using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace DshSolidWorks
{
    public class BridgeError : Exception
    {
        public string Code;
        public string Step;
        public bool Retryable;

        public BridgeError(string code, string message) : base(message)
        {
            Code = code;
            Retryable = false;
        }

        public BridgeError(string code, string message, string step, bool retryable) : base(message)
        {
            Code = code;
            Step = step;
            Retryable = retryable;
        }
    }

    public class FeatureRecord
    {
        public string Id;
        public string Kind;
        public string SwName;
        public IFeature Feature;
        public bool Success;
        public string Error;
        public int SketchStatus = -1;
        public int AutoDimensionStatus = 0;
    }

    public class BuildState
    {
        public string Id;
        public string Kind = "part";
        public string Name;
        public IModelDoc2 Doc;
        public IAssemblyDoc Assembly;
        public string Title;
        public string CurrentPath;
        public string CheckpointDir;
        public string StagingDir;
        public string LastCheckpoint;
        public Dictionary<string, FeatureRecord> Features = new Dictionary<string, FeatureRecord>();
        public List<string> FeatureOrder = new List<string>();
        public Dictionary<string, IFeature> FeatureObjects = new Dictionary<string, IFeature>();
        public Dictionary<string, string> BasePlaneNames = new Dictionary<string, string>();
        public Dictionary<string, DatumPlaneState> DatumPlanes = new Dictionary<string, DatumPlaneState>();
        public List<ComponentState> Components = new List<ComponentState>();
        public List<MateState> Mates = new List<MateState>();
        public int AppliedMates = 0;
        public string SourcePath;
        public string TemplatePath;
        public List<DrawingViewState> DrawingViews = new List<DrawingViewState>();
        public int BomRows = 0;
        public int BalloonCount = 0;
        public int DimensionCount = 0;
        public int NoteCount = 0;
        public BomTableAnnotation BomTable;
        public IView BomView;
    }

    public class ComponentState
    {
        public string Id;
        public string Label;
        public string File;
        public string SwName;
        public bool Fixed;
        public Component2 Component;
    }

    public class MateRefState
    {
        public ComponentState Component;
        public IEntity Entity;
        public IFeature Feature;
        public string Kind;
    }

    public class DrawingViewState
    {
        public string Id;
        public string Label;
        public string Kind;
        public string Orientation;
        public IView View;
        public double[] PositionMm;
    }

    public class MateState
    {
        public string Id;
        public string Label;
        public string Type;
        public int MateType;
        public int Align;
        public bool Flip;
        public double Distance;
        public Dictionary<string, object> RefADef;
        public Dictionary<string, object> RefBDef;
        public MateRefState RefA;
        public MateRefState RefB;
        public string Status = "pending";
        public string SwName;
        public string Error;
    }

    public class DatumPlaneState
    {
        public string Id;
        public string Label;
        public string FeatureName;
        public double[] OriginMm;
        public double[] UMm;
        public double[] VMm;
    }

    public class SketchContext
    {
        public bool Custom;
        public string BaseName;
        public double[] OriginMm;
        public double[] UMm;
        public double[] VMm;
        public MathTransform ModelToSketch;
        public bool NormalFlipped;
    }

    public class Bridge
    {
        private ISldWorks app;
        private Dictionary<string, BuildState> builds = new Dictionary<string, BuildState>();
        private JavaScriptSerializer json = new JavaScriptSerializer();
        private string executableHint;
        private const int MmPerM = 1000;
        private const double CubicMmPerCubicM = 1000000000.0;

        public Bridge()
        {
            json.MaxJsonLength = int.MaxValue;
            json.RecursionLimit = 100;
        }

        private void Log(string message)
        {
            try { Console.Error.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + message); }
            catch { }
        }

        public static Dictionary<string, object> Dict(object value, string what)
        {
            Dictionary<string, object> d = value as Dictionary<string, object>;
            if (d == null) throw new BridgeError("BAD_REQUEST", what + " 必须是对象");
            return d;
        }

        public static object[] AsArray(object value, string what)
        {
            object[] a = value as object[];
            if (a == null) throw new BridgeError("BAD_REQUEST", what + " 必须是数组");
            return a;
        }

        public static object Field(Dictionary<string, object> d, string key)
        {
            object value;
            if (!d.TryGetValue(key, out value)) return null;
            return value;
        }

        public static string Str(Dictionary<string, object> d, string key, string fallback)
        {
            object value = Field(d, key);
            if (value == null) return fallback;
            string s = value as string;
            if (s == null) throw new BridgeError("BAD_REQUEST", key + " 必须是字符串");
            return s;
        }

        public static double Num(Dictionary<string, object> d, string key, double fallback)
        {
            object value = Field(d, key);
            if (value == null) return fallback;
            try { return Convert.ToDouble(value); }
            catch { throw new BridgeError("BAD_REQUEST", key + " 必须是数字"); }
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool fallback)
        {
            object value = Field(d, key);
            if (value == null) return fallback;
            if (value is bool) return (bool)value;
            throw new BridgeError("BAD_REQUEST", key + " 必须是布尔值");
        }

        public static double[] Doubles(object value, string what)
        {
            object[] a = value as object[];
            if (a != null)
            {
                double[] r = new double[a.Length];
                for (int i = 0; i < a.Length; i++) r[i] = Convert.ToDouble(a[i]);
                return r;
            }
            double[] d = value as double[];
            if (d != null) return d;
            throw new BridgeError("INTERNAL", what + " 不是数字数组");
        }

        public static double[] Point2(object value, string what)
        {
            double[] p = Doubles(value, what);
            if (p.Length != 2) throw new BridgeError("BAD_REQUEST", what + " 必须有两个数");
            return p;
        }

        private static double Round(double value, int digits)
        {
            return Math.Round(value, digits);
        }

        private static string VersionString(FileVersionInfo info)
        {
            if (info == null) return null;
            return info.FileMajorPart + "." + info.FileMinorPart + "." + info.FileBuildPart + "." + info.FilePrivatePart;
        }

        private string FindExecutable(string provided)
        {
            if (!string.IsNullOrEmpty(provided) && File.Exists(provided)) return provided;
            if (!string.IsNullOrEmpty(executableHint) && File.Exists(executableHint)) return executableHint;
            try
            {
                using (RegistryKey clsidKey = Registry.ClassesRoot.OpenSubKey("SldWorks.Application\\CLSID"))
                {
                    if (clsidKey != null)
                    {
                        string clsid = clsidKey.GetValue("") as string;
                        if (!string.IsNullOrEmpty(clsid))
                        {
                            using (RegistryKey serverKey = Registry.ClassesRoot.OpenSubKey("CLSID\\" + clsid + "\\LocalServer32"))
                            {
                                if (serverKey != null)
                                {
                                    string command = serverKey.GetValue("") as string;
                                    if (!string.IsNullOrEmpty(command))
                                    {
                                        string path = command.Trim();
                                        if (path.StartsWith("\""))
                                        {
                                            int end = path.IndexOf('"', 1);
                                            if (end > 0) path = path.Substring(1, end - 1);
                                        }
                                        else
                                        {
                                            int end = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                                            if (end > 0) path = path.Substring(0, end + 4);
                                        }
                                        if (File.Exists(path)) return path;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log("registry lookup failed: " + ex.Message); }
            string[] candidates = new string[]
            {
                @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe",
                @"D:\SW\SOLIDWORKS\SLDWORKS.exe"
            };
            foreach (string candidate in candidates) if (File.Exists(candidate)) return candidate;
            return null;
        }

        private string FindTemplate(bool drawing, string provided)
        {
            if (!string.IsNullOrEmpty(provided) && File.Exists(provided)) return provided;
            try
            {
                int preference = drawing
                    ? (int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing
                    : (int)swUserPreferenceStringValue_e.swDefaultTemplatePart;
                string fromApp = app == null ? null : app.GetUserPreferenceStringValue(preference);
                if (!string.IsNullOrEmpty(fromApp) && File.Exists(fromApp)) return fromApp;
            }
            catch (Exception ex) { Log("template preference lookup failed: " + ex.Message); }
            try
            {
                string pattern = drawing ? "*.drwdot" : "*.prtdot";
                string preferred = drawing ? "gb_a3.drwdot" : "gb_part.prtdot";
                List<string> roots = new List<string>();
                roots.Add(@"C:\ProgramData\SOLIDWORKS");
                string roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(roaming)) roots.Add(Path.Combine(roaming, "SOLIDWORKS"));
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    string[] dirs = Directory.GetDirectories(root, "SOLIDWORKS *");
                    System.Array.Sort(dirs);
                    System.Array.Reverse(dirs);
                    foreach (string dir in dirs)
                    {
                        string templates = Path.Combine(dir, "templates");
                        if (!Directory.Exists(templates)) continue;
                        string preferredPath = Path.Combine(templates, preferred);
                        if (File.Exists(preferredPath)) return preferredPath;
                        string[] files = Directory.GetFiles(templates, pattern);
                        if (files.Length > 0) return files[0];
                    }
                }
            }
            catch (Exception ex) { Log("template scan failed: " + ex.Message); }
            return null;
        }

        private string FindAssemblyTemplate(string provided)
        {
            if (!string.IsNullOrEmpty(provided) && File.Exists(provided)) return provided;
            try
            {
                string fromApp = app == null ? null
                    : app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly);
                if (!string.IsNullOrEmpty(fromApp) && File.Exists(fromApp)) return fromApp;
            }
            catch (Exception ex) { Log("assembly template preference lookup failed: " + ex.Message); }
            try
            {
                string pattern = "*.asmdot";
                string preferred = "gb_assembly.asmdot";
                List<string> roots = new List<string>();
                roots.Add(@"C:\ProgramData\SOLIDWORKS");
                string roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(roaming)) roots.Add(Path.Combine(roaming, "SOLIDWORKS"));
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    string[] dirs = Directory.GetDirectories(root, "SOLIDWORKS *");
                    System.Array.Sort(dirs);
                    System.Array.Reverse(dirs);
                    foreach (string dir in dirs)
                    {
                        string templates = Path.Combine(dir, "templates");
                        if (!Directory.Exists(templates)) continue;
                        string preferredPath = Path.Combine(templates, preferred);
                        if (File.Exists(preferredPath)) return preferredPath;
                        string[] files = Directory.GetFiles(templates, pattern);
                        if (files.Length > 0) return files[0];
                    }
                }
            }
            catch (Exception ex) { Log("assembly template scan failed: " + ex.Message); }
            return null;
        }

        private ISldWorks TryAttach()
        {
            try
            {
                object active = Marshal.GetActiveObject("SldWorks.Application");
                ISldWorks attached = active as ISldWorks;
                if (attached != null) return attached;
            }
            catch { }
            try
            {
                IRunningObjectTable rot;
                if (GetRunningObjectTable(0, out rot) == 0 && rot != null)
                {
                    IEnumMoniker enumMoniker;
                    rot.EnumRunning(out enumMoniker);
                    if (enumMoniker != null)
                    {
                        IMoniker[] monikers = new IMoniker[1];
                        while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0)
                        {
                            try
                            {
                                IBindCtx ctx;
                                CreateBindCtx(0, out ctx);
                                string name;
                                monikers[0].GetDisplayName(ctx, null, out name);
                                if (name.StartsWith("SolidWorks_PID_", StringComparison.OrdinalIgnoreCase) ||
                                    name.IndexOf("B2F1524F", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    object candidate;
                                    rot.GetObject(monikers[0], out candidate);
                                    ISldWorks attached = candidate as ISldWorks;
                                    if (attached != null) return attached;
                                }
                            }
                            catch (Exception ex) { Log("ROT member failed: " + ex.Message); }
                        }
                    }
                }
            }
            catch (Exception ex) { Log("ROT enumeration failed: " + ex.Message); }
            return null;
        }

        [DllImport("ole32.dll")]
        private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable rot);
        [DllImport("ole32.dll")]
        private static extern int CreateBindCtx(int reserved, out IBindCtx ctx);

        private ISldWorks Connect(string executable, bool launch)
        {
            if (!string.IsNullOrEmpty(executable)) executableHint = executable;
            if (app != null)
            {
                try { app.RevisionNumber(); return app; }
                catch { app = null; }
            }
            app = TryAttach();
            if (app != null)
            {
                try { app.Visible = true; } catch { }
                return app;
            }
            if (!launch)
            {
                throw new BridgeError("SW_NOT_RUNNING", "SolidWorks 没有运行，无法连接。");
            }
            Process[] processes = Process.GetProcessesByName("SLDWORKS");
            if (processes == null || processes.Length == 0)
            {
                string exe = FindExecutable(executable);
                if (string.IsNullOrEmpty(exe))
                {
                    throw new BridgeError("SW_NOT_FOUND", "找不到 SolidWorks。请在插件配置里填写 solidworksExecutable。");
                }
                Log("starting SolidWorks: " + exe);
                try
                {
                    ProcessStartInfo info = new ProcessStartInfo();
                    info.FileName = exe;
                    info.UseShellExecute = true;
                    Process.Start(info);
                }
                catch (Exception ex)
                {
                    throw new BridgeError("SW_START_FAILED", "无法启动 SolidWorks：" + ex.Message, null, false);
                }
            }
            else
            {
                Log("SolidWorks process exists, waiting for automation registration");
            }
            for (int i = 0; i < 120; i++)
            {
                app = TryAttach();
                if (app != null)
                {
                    try { app.Visible = true; } catch { }
                    return app;
                }
                Thread.Sleep(2000);
            }
            throw new BridgeError("SW_NOT_READY", "SolidWorks 已启动，但两分钟内没有响应。请查看 SolidWorks 是否有启动对话框或许可提示，处理后再试。");
        }

        private IFeature LastFeature(IModelDoc2 doc)
        {
            IFeature first = doc.FirstFeature() as IFeature;
            IFeature last = null;
            while (first != null)
            {
                last = first;
                first = first.GetNextFeature() as IFeature;
            }
            return last;
        }

        private IFeature FindLastFeatureOfType(IModelDoc2 doc, string typeName)
        {
            IFeature first = doc.FirstFeature() as IFeature;
            IFeature found = null;
            while (first != null)
            {
                if (first.GetTypeName2() == typeName) found = first;
                first = first.GetNextFeature() as IFeature;
            }
            return found;
        }

        private void FindBasePlanes(IModelDoc2 doc, BuildState build)
        {
            IFeature first = doc.FirstFeature() as IFeature;
            List<IFeature> planes = new List<IFeature>();
            while (first != null)
            {
                if (first.GetTypeName2() == "RefPlane") planes.Add(first);
                first = first.GetNextFeature() as IFeature;
            }
            string[] keys = new string[] { "Front", "Top", "Right" };
            foreach (IFeature plane in planes)
            {
                string upper = (plane.Name ?? "").ToUpperInvariant();
                if (upper.Contains("FRONT") || plane.Name.Contains("前视")) build.BasePlaneNames["Front"] = plane.Name;
                if (upper.Contains("TOP") || plane.Name.Contains("上视")) build.BasePlaneNames["Top"] = plane.Name;
                if (upper.Contains("RIGHT") || plane.Name.Contains("右视")) build.BasePlaneNames["Right"] = plane.Name;
            }
            if (planes.Count >= 3)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (!build.BasePlaneNames.ContainsKey(keys[i])) build.BasePlaneNames[keys[i]] = planes[i].Name;
                }
            }
            foreach (string key in keys)
            {
                if (!build.BasePlaneNames.ContainsKey(key))
                    throw new BridgeError("NO_BASE_PLANE", "当前零件模板里找不到 " + key + " 基准面。");
            }
        }

        private IFeature FindFeatureByName(IModelDoc2 doc, string name)
        {
            IFeature first = doc.FirstFeature() as IFeature;
            while (first != null)
            {
                if (first.Name == name) return first;
                first = first.GetNextFeature() as IFeature;
            }
            return null;
        }

        private void AddDatumPlanes(BuildState b, Dictionary<string, object> p)
        {
            object raw = Field(p, "planes");
            if (raw == null) return;
            object[] planes = raw as object[];
            if (planes == null) throw new BridgeError("BAD_REQUEST", "planes 必须是数组");
            foreach (object item in planes)
            {
                Dictionary<string, object> plane = Dict(item, "plane");
                string id = Str(plane, "id", "");
                string label = Str(plane, "label", "");
                if (id == "" || label == "") throw new BridgeError("BAD_REQUEST", "自定义基准面缺少 id 或 label");
                if (b.DatumPlanes.ContainsKey(id)) throw new BridgeError("PLANE_DUPLICATE", "自定义基准面 id 重复：" + id);
                double[] origin = ReadVector(Field(plane, "origin"), "plane.origin");
                double[] u = ReadVector(Field(plane, "u"), "plane.u");
                double[] v = ReadVector(Field(plane, "v"), "plane.v");
                double[] n = UnitNormal(u, v);
                double ul = Length(u), vl = Length(v);
                if (Math.Abs(ul - 1) > 1e-3 || Math.Abs(vl - 1) > 1e-3)
                    throw new BridgeError("BAD_PLANE", "自定义基准面 " + id + " 的 u/v 必须是单位向量。");
                double dot = u[0] * v[0] + u[1] * v[1] + u[2] * v[2];
                if (Math.Abs(dot) > 1e-3)
                    throw new BridgeError("BAD_PLANE", "自定义基准面 " + id + " 的 u/v 必须正交。");
                ClearSelection(b.Doc);
                ISketchManager sm = b.Doc.SketchManager as ISketchManager;
                sm.AddToDB = true;
                sm.DisplayWhenAdded = false;
                sm.Insert3DSketch(true);
                double scale = 25;
                ISketchPoint p0 = sm.CreatePoint(origin[0] / MmPerM, origin[1] / MmPerM, origin[2] / MmPerM) as ISketchPoint;
                ISketchPoint p1 = sm.CreatePoint((origin[0] + u[0] * scale) / MmPerM,
                    (origin[1] + u[1] * scale) / MmPerM, (origin[2] + u[2] * scale) / MmPerM) as ISketchPoint;
                ISketchPoint p2 = sm.CreatePoint((origin[0] + v[0] * scale) / MmPerM,
                    (origin[1] + v[1] * scale) / MmPerM, (origin[2] + v[2] * scale) / MmPerM) as ISketchPoint;
                if (p0 == null || p1 == null || p2 == null)
                    throw new BridgeError("PLANE_CREATE_FAILED", "自定义基准面 " + id + " 的定位点创建失败。");
                sm.Insert3DSketch(true);
                IFeature sketchFeature = FindLastFeatureOfType(b.Doc, "3DProfileFeature");
                ClearSelection(b.Doc);
                if (!p0.Select(false)) throw new BridgeError("PLANE_CREATE_FAILED", "选不中基准面定位点。");
                if (!p1.Select(true)) throw new BridgeError("PLANE_CREATE_FAILED", "选不中基准面定位点。");
                if (!p2.Select(true)) throw new BridgeError("PLANE_CREATE_FAILED", "选不中基准面定位点。");
                object planeObj = b.Doc.CreatePlaneThru3Points3(true);
                if (planeObj == null) throw new BridgeError("PLANE_CREATE_FAILED", "三点创建基准面失败：" + label);
                IFeature planeFeature = FindLastFeatureOfType(b.Doc, "RefPlane");
                if (planeFeature == null) throw new BridgeError("PLANE_CREATE_FAILED", "创建基准面后找不到它：" + label);
                try { planeFeature.Name = label; } catch { }
                if (sketchFeature != null)
                {
                    try { sketchFeature.Name = label + "定位草图"; } catch { }
                }
                ClearSelection(b.Doc);
                DatumPlaneState state = new DatumPlaneState();
                state.Id = id;
                state.Label = label;
                state.FeatureName = planeFeature.Name;
                state.OriginMm = origin;
                state.UMm = u;
                state.VMm = v;
                b.DatumPlanes[id] = state;
                b.Doc.ForceRebuild3(false);
                sm.AddToDB = false;
                sm.DisplayWhenAdded = true;
            }
        }

        private void ClearSelection(IModelDoc2 doc)
        {
            doc.ClearSelection2(true);
        }

        private bool SelectPlaneByName(IModelDoc2 doc, string name)
        {
            IModelDocExtension ext = doc.Extension as IModelDocExtension;
            return ext.SelectByID2(name, "PLANE", 0, 0, 0, false, 0, null, 0);
        }

        private void SelectSketchPlane(BuildState build, string baseName, double offsetMm)
        {
            string basePlaneName = build.BasePlaneNames[baseName];
            ClearSelection(build.Doc);
            if (offsetMm == 0)
            {
                if (!SelectPlaneByName(build.Doc, basePlaneName))
                    throw new BridgeError("PLANE_SELECT_FAILED", "选不中 " + baseName + " 基准面。");
                return;
            }
            if (!SelectPlaneByName(build.Doc, basePlaneName))
                throw new BridgeError("PLANE_SELECT_FAILED", "选不中 " + baseName + " 基准面。");
            int constraint = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
            double distance = offsetMm;
            if (distance < 0)
            {
                distance = -distance;
                constraint |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
            }
            object planeObj = build.Doc.FeatureManager.InsertRefPlane(
                constraint, distance / MmPerM, 0, 0, 0, 0);
            if (planeObj == null) throw new BridgeError("PLANE_CREATE_FAILED", "创建偏移基准面失败。");
            IFeature plane = FindLastFeatureOfType(build.Doc, "RefPlane");
            if (plane == null) throw new BridgeError("PLANE_CREATE_FAILED", "创建偏移基准面后找不到它。");
            ClearSelection(build.Doc);
            if (!SelectPlaneByName(build.Doc, plane.Name))
                throw new BridgeError("PLANE_SELECT_FAILED", "创建了偏移基准面，但选不中它。");
        }

        private static double[] MapToSketch(string baseName, double u, double v)
        {
            // The recipe uses a deliberately global orientation:
            // Front: u=X, v=Y; Top: u=X, v=Z; Right: u=Z, v=Y.
            // SolidWorks sketch-local coordinates on Top and Right mirror one axis.
            if (baseName == "Top") return new double[] { u, -v };
            if (baseName == "Right") return new double[] { -u, v };
            return new double[] { u, v };
        }

        private static bool IsMirrored(string baseName)
        {
            return baseName == "Top" || baseName == "Right";
        }

        private static double[] Cross(double[] a, double[] b)
        {
            return new double[]
            {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0]
            };
        }

        private static double Length(double[] a)
        {
            return Math.Sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2]);
        }

        private static double[] UnitNormal(double[] u, double[] v)
        {
            double[] n = Cross(u, v);
            double len = Length(n);
            if (len < 1e-12) throw new BridgeError("BAD_PLANE", "自定义基准面的 u 和 v 平行，无法确定法向。");
            return new double[] { n[0] / len, n[1] / len, n[2] / len };
        }

        private static double[] AddScaled3(double[] a, double[] b, double sb, double[] c, double sc)
        {
            return new double[]
            {
                a[0] + b[0] * sb + c[0] * sc,
                a[1] + b[1] * sb + c[1] * sc,
                a[2] + b[2] * sb + c[2] * sc
            };
        }

        private static double[] ReadVector(object value, string what)
        {
            double[] raw = Doubles(value, what);
            if (raw.Length != 3) throw new BridgeError("BAD_REQUEST", what + " 必须有三个数");
            return raw;
        }

        private static double[] ReadVector6(object value, string what)
        {
            double[] raw = Doubles(value, what);
            if (raw.Length != 6) throw new BridgeError("INTERNAL", what + " 必须有六个数");
            return raw;
        }

        private double[] MathArray(object value)
        {
            double[] doubles = value as double[];
            if (doubles != null) return doubles;
            object[] objects = value as object[];
            if (objects == null) throw new BridgeError("INTERNAL", "SolidWorks 返回的点数据格式不对。");
            double[] result = new double[objects.Length];
            for (int i = 0; i < objects.Length; i++) result[i] = Convert.ToDouble(objects[i]);
            return result;
        }

        private double[] TransformMmToSketch(SketchContext ctx, double[] pointMm)
        {
            IMathUtility math = app.GetMathUtility() as IMathUtility;
            if (math == null) throw new BridgeError("INTERNAL", "拿不到 SolidWorks 数学工具。");
            double[] meters = new double[]
            {
                pointMm[0] / MmPerM,
                pointMm[1] / MmPerM,
                pointMm[2] / MmPerM
            };
            IMathPoint mathPoint = math.CreatePoint(meters) as IMathPoint;
            if (mathPoint == null) throw new BridgeError("INTERNAL", "创建 SolidWorks 数学点失败。");
            mathPoint = mathPoint.MultiplyTransform(ctx.ModelToSketch) as IMathPoint;
            if (mathPoint == null) throw new BridgeError("INTERNAL", "应用 SolidWorks 草图变换失败。");
            double[] local = MathArray(mathPoint.ArrayData);
            return new double[] { local[0] * MmPerM, local[1] * MmPerM, local[2] * MmPerM };
        }

        private bool ComputeNormalFlipped(SketchContext ctx)
        {
            double[] n = UnitNormal(ctx.UMm, ctx.VMm);
            double[] origin = ctx.OriginMm;
            double[] plus = new double[] { origin[0] + n[0], origin[1] + n[1], origin[2] + n[2] };
            double[] a = TransformMmToSketch(ctx, origin);
            double[] b = TransformMmToSketch(ctx, plus);
            return b[2] - a[2] < 0;
        }

        private double[] MapContext(SketchContext ctx, double u, double v)
        {
            if (!ctx.Custom) return MapToSketch(ctx.BaseName, u, v);
            double[] model = AddScaled3(ctx.OriginMm, ctx.UMm, u, ctx.VMm, v);
            double[] local = TransformMmToSketch(ctx, model);
            return new double[] { local[0], local[1] };
        }

        private SketchContext BeginFeatureSketch(BuildState build, Dictionary<string, object> plane)
        {
            SketchContext ctx = new SketchContext();
            string datum = Str(plane, "datum", null);
            if (!string.IsNullOrEmpty(datum))
            {
                DatumPlaneState state;
                if (!build.DatumPlanes.TryGetValue(datum, out state))
                    throw new BridgeError("NO_PLANE", "找不到自定义基准面 " + datum + "。");
                ClearSelection(build.Doc);
                if (!SelectPlaneByName(build.Doc, state.FeatureName))
                    throw new BridgeError("PLANE_SELECT_FAILED", "选不中自定义基准面 " + state.Label + "。");
                ctx.Custom = true;
                ctx.OriginMm = state.OriginMm;
                ctx.UMm = state.UMm;
                ctx.VMm = state.VMm;
                ISketchManager sm = build.Doc.SketchManager as ISketchManager;
                sm.AddToDB = true;
                sm.DisplayWhenAdded = false;
                sm.InsertSketch(true);
                ISketch sketch = sm.ActiveSketch as ISketch;
                if (sketch == null) throw new BridgeError("SKETCH_CREATE_FAILED", "无法在自定义基准面上进入草图。");
                ctx.ModelToSketch = sketch.ModelToSketchTransform;
                if (ctx.ModelToSketch == null) throw new BridgeError("SKETCH_CREATE_FAILED", "拿不到自定义基准面的草图变换。");
                ctx.NormalFlipped = ComputeNormalFlipped(ctx);
                return ctx;
            }
            string baseName = Str(plane, "base", "Top");
            double offset = Num(plane, "offset", 0);
            ctx.Custom = false;
            ctx.BaseName = baseName;
            BeginSketch(build, baseName, offset);
            return ctx;
        }

        private void BeginSketch(BuildState build, string baseName, double offsetMm)
        {
            SelectSketchPlane(build, baseName, offsetMm);
            ISketchManager sm = build.Doc.SketchManager as ISketchManager;
            sm.AddToDB = true;
            sm.DisplayWhenAdded = false;
            sm.InsertSketch(true);
            if (sm.ActiveSketch == null) throw new BridgeError("SKETCH_CREATE_FAILED", "无法进入草图。");
        }

        private IFeature EndSketch(BuildState build, out int constrainedStatus, out int autoDimStatus)
        {
            ISketchManager sm = build.Doc.SketchManager as ISketchManager;
            autoDimStatus = 0;
            ISketch sketch = sm.ActiveSketch as ISketch;
            if (sketch != null)
            {
                try
                {
                    autoDimStatus = sm.FullyDefineSketch(true, true, 1023, true,
                        (int)swAutodimScheme_e.swAutodimSchemeBaseline, null,
                        (int)swAutodimScheme_e.swAutodimSchemeBaseline, null,
                        (int)swAutodimHorizontalPlacement_e.swAutodimHorizontalPlacementAbove,
                        (int)swAutodimVerticalPlacement_e.swAutodimVerticalPlacementRight);
                }
                catch (Exception ex)
                {
                    Log("FullyDefineSketch failed: " + ex.Message);
                    autoDimStatus = -1;
                }
            }
            sm.InsertSketch(true);
            sm.AddToDB = false;
            sm.DisplayWhenAdded = true;
            constrainedStatus = -1;
            if (sketch != null)
            {
                try { constrainedStatus = sketch.GetConstrainedStatus(); } catch { }
            }
            IFeature feature = FindLastFeatureOfType(build.Doc, "ProfileFeature");
            if (feature == null) throw new BridgeError("SKETCH_CREATE_FAILED", "草图创建后找不到对应的草图特征。");
            return feature;
        }

        private object CreateLine(ISketchManager sm, double x1, double y1, double x2, double y2)
        {
            object seg = sm.CreateLine(x1 / MmPerM, y1 / MmPerM, 0, x2 / MmPerM, y2 / MmPerM, 0);
            if (seg == null) throw new BridgeError("SKETCH_FAILED", "创建草图直线失败。");
            return seg;
        }

        private object CreateCircle(ISketchManager sm, double x, double y, double diameterMm)
        {
            object seg = sm.CreateCircleByRadius(x / MmPerM, y / MmPerM, 0, diameterMm / 2 / MmPerM);
            if (seg == null) throw new BridgeError("SKETCH_FAILED", "创建草图圆失败。");
            return seg;
        }

        private double[] GeometryBounds(string baseName, Dictionary<string, object> profile)
        {
            Dictionary<string, object> p = profile;
            string type = Str(p, "type", "");
            double minU = Double.MaxValue, maxU = Double.MinValue, minV = Double.MaxValue, maxV = Double.MinValue;
            Action<double, double> add = delegate(double u, double v)
            {
                if (u < minU) minU = u; if (u > maxU) maxU = u;
                if (v < minV) minV = v; if (v > maxV) maxV = v;
            };
            if (type == "rectangle")
            {
                double[] c = Point2(Field(p, "center"), "center");
                double w = Num(p, "width", 0), h = Num(p, "height", 0);
                add(c[0] - w / 2, c[1] - h / 2); add(c[0] + w / 2, c[1] + h / 2);
            }
            else if (type == "circle")
            {
                double[] c = Point2(Field(p, "center"), "center");
                double d = Num(p, "diameter", 0);
                add(c[0] - d / 2, c[1] - d / 2); add(c[0] + d / 2, c[1] + d / 2);
            }
            else if (type == "polygon")
            {
                object[] pts = AsArray(Field(p, "points"), "points");
                foreach (object pt in pts) { double[] q = Point2(pt, "point"); add(q[0], q[1]); }
            }
            else if (type == "segments")
            {
                object[] items = AsArray(Field(p, "items"), "items");
                foreach (object item in items)
                {
                    Dictionary<string, object> seg = Dict(item, "segment");
                    if (Str(seg, "type", "") == "arc")
                    {
                        double[] c = Point2(Field(seg, "center"), "center");
                        double r = Num(seg, "radius", 0);
                        add(c[0] - r, c[1] - r); add(c[0] + r, c[1] + r);
                    }
                    else
                    {
                        double[] from = Point2(Field(seg, "from"), "from");
                        double[] to = Point2(Field(seg, "to"), "to");
                        add(from[0], from[1]); add(to[0], to[1]);
                    }
                }
            }
            return new double[] { minU, maxU, minV, maxV };
        }

        private void AddProfileGeometry(BuildState build, SketchContext ctx, Dictionary<string, object> profile)
        {
            ISketchManager sm = build.Doc.SketchManager as ISketchManager;
            string type = Str(profile, "type", "");
            if (type == "rectangle")
            {
                double[] c = Point2(Field(profile, "center"), "center");
                double w = Num(profile, "width", 0), h = Num(profile, "height", 0);
                if (ctx.Custom)
                {
                    double[][] corners = new double[][]
                    {
                        new double[] { c[0] - w / 2, c[1] - h / 2 },
                        new double[] { c[0] + w / 2, c[1] - h / 2 },
                        new double[] { c[0] + w / 2, c[1] + h / 2 },
                        new double[] { c[0] - w / 2, c[1] + h / 2 }
                    };
                    for (int i = 0; i < corners.Length; i++)
                    {
                        double[] a = MapContext(ctx, corners[i][0], corners[i][1]);
                        double[] b = MapContext(ctx, corners[(i + 1) % corners.Length][0], corners[(i + 1) % corners.Length][1]);
                        CreateLine(sm, a[0], a[1], b[0], b[1]);
                    }
                    return;
                }
                double[] p1 = MapContext(ctx, c[0] - w / 2, c[1] - h / 2);
                double[] p2 = MapContext(ctx, c[0] + w / 2, c[1] + h / 2);
                double x1 = Math.Min(p1[0], p2[0]) / MmPerM, x2 = Math.Max(p1[0], p2[0]) / MmPerM;
                double y1 = Math.Min(p1[1], p2[1]) / MmPerM, y2 = Math.Max(p1[1], p2[1]) / MmPerM;
                object rect = sm.CreateCornerRectangle(x1, y1, 0, x2, y2, 0);
                if (rect == null) throw new BridgeError("SKETCH_FAILED", "创建矩形失败。");
                return;
            }
            if (type == "circle")
            {
                double[] c = Point2(Field(profile, "center"), "center");
                double[] p = MapContext(ctx, c[0], c[1]);
                CreateCircle(sm, p[0], p[1], Num(profile, "diameter", 0));
                return;
            }
            if (type == "polygon")
            {
                object[] pts = AsArray(Field(profile, "points"), "points");
                double[][] map = new double[pts.Length][];
                for (int i = 0; i < pts.Length; i++)
                {
                    double[] q = Point2(pts[i], "point");
                    map[i] = MapContext(ctx, q[0], q[1]);
                }
                for (int i = 0; i < map.Length; i++)
                {
                    double[] a = map[i], b = map[(i + 1) % map.Length];
                    CreateLine(sm, a[0], a[1], b[0], b[1]);
                }
                return;
            }
            if (type == "segments")
            {
                object[] items = AsArray(Field(profile, "items"), "items");
                foreach (object item in items)
                {
                    Dictionary<string, object> seg = Dict(item, "segment");
                    if (Str(seg, "type", "") == "arc")
                    {
                        double[] c = Point2(Field(seg, "center"), "center");
                        double r = Num(seg, "radius", 0);
                        double sa = Num(seg, "startAngle", 0), ea = Num(seg, "endAngle", 0);
                        double sr = sa * Math.PI / 180, er = ea * Math.PI / 180;
                        double[] s = MapContext(ctx, c[0] + r * Math.Cos(sr), c[1] + r * Math.Sin(sr));
                        double[] e = MapContext(ctx, c[0] + r * Math.Cos(er), c[1] + r * Math.Sin(er));
                        double[] cc = MapContext(ctx, c[0], c[1]);
                        bool clockwise = Bool(seg, "clockwise", false);
                        if (ctx.Custom ? ctx.NormalFlipped : IsMirrored(ctx.BaseName)) clockwise = !clockwise;
                        short direction = (short)(clockwise ? -1 : 1);
                        object arc = sm.CreateArc(cc[0] / MmPerM, cc[1] / MmPerM, 0,
                            s[0] / MmPerM, s[1] / MmPerM, 0,
                            e[0] / MmPerM, e[1] / MmPerM, 0, direction);
                        if (arc == null) throw new BridgeError("SKETCH_FAILED", "创建草图圆弧失败。");
                    }
                    else
                    {
                        double[] from = Point2(Field(seg, "from"), "from");
                        double[] to = Point2(Field(seg, "to"), "to");
                        double[] a = MapContext(ctx, from[0], from[1]);
                        double[] b = MapContext(ctx, to[0], to[1]);
                        CreateLine(sm, a[0], a[1], b[0], b[1]);
                    }
                }
                return;
            }
            throw new BridgeError("BAD_REQUEST", "未知的轮廓类型 " + type);
        }

        private IFeature AddExtrude(BuildState b, Dictionary<string, object> feature, out int sketchStatus, out int autoDimStatus)
        {
            Dictionary<string, object> plane = Dict(Field(feature, "plane"), "plane");
            SketchContext ctx = BeginFeatureSketch(b, plane);
            AddProfileGeometry(b, ctx, Dict(Field(feature, "profile"), "profile"));
            IFeature sketch = EndSketch(b, out sketchStatus, out autoDimStatus);
            ClearSelection(b.Doc);
            sketch.Select2(false, 0);
            string operation = Str(feature, "operation", "boss");
            bool through = Bool(feature, "through", false);
            double depth = Num(feature, "depth", 0);
            string direction = Str(feature, "direction", "forward");
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            object created;
            if (operation == "boss")
            {
                int endCondition = direction == "symmetric"
                    ? (int)swEndConditions_e.swEndCondMidPlane
                    : (int)swEndConditions_e.swEndCondBlind;
                // For extrusions, the third flag reverses the direction; the second
                // flag is the flip-side-to-cut control (not meaningful for a boss).
                bool reverseDir = (direction == "reverse") ^ (ctx.Custom && ctx.NormalFlipped);
                created = fm.FeatureExtrusion2(true, false, reverseDir, endCondition, 0,
                    depth / MmPerM, 0, false, false, false, false, 0, 0,
                    false, false, false, false, true, true, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false);
            }
            else
            {
                int endCondition1;
                int endCondition2;
                bool singleDirection;
                double d1;
                double d2;
                bool cutDir;
                if (through)
                {
                    singleDirection = false;
                    endCondition1 = (int)swEndConditions_e.swEndCondThroughAll;
                    endCondition2 = (int)swEndConditions_e.swEndCondThroughAll;
                    cutDir = false;
                    d1 = 0;
                    d2 = 0;
                }
                else
                {
                    singleDirection = true;
                    endCondition1 = (int)swEndConditions_e.swEndCondBlind;
                    endCondition2 = 0;
                    cutDir = (direction == "forward") ^ (ctx.Custom && ctx.NormalFlipped);
                    d1 = depth;
                    d2 = 0;
                }
                // In FeatureCut4 the second flag flips the side to cut, not the direction.
                // Dir (the third flag) reverses the default cut direction.
                created = fm.FeatureCut4(singleDirection, false, cutDir, endCondition1, endCondition2,
                    d1 / MmPerM, d2 / MmPerM, false, false, false, false, 0, 0,
                    false, false, false, false, false, true, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
            }
            return created as IFeature;
        }

        private IFeature AddHole(BuildState b, Dictionary<string, object> feature, out int sketchStatus, out int autoDimStatus)
        {
            Dictionary<string, object> plane = Dict(Field(feature, "plane"), "plane");
            SketchContext ctx = BeginFeatureSketch(b, plane);
            ISketchManager sm = b.Doc.SketchManager as ISketchManager;
            double diameter = Num(feature, "diameter", 0);
            object[] positions = AsArray(Field(feature, "positions"), "positions");
            foreach (object pos in positions)
            {
                double[] p = Point2(pos, "position");
                double[] local = MapContext(ctx, p[0], p[1]);
                CreateCircle(sm, local[0], local[1], diameter);
            }
            IFeature sketch = EndSketch(b, out sketchStatus, out autoDimStatus);
            ClearSelection(b.Doc);
            sketch.Select2(false, 0);
            bool through = Bool(feature, "through", false);
            double depth = Num(feature, "depth", 0);
            string direction = Str(feature, "direction", "forward");
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            bool singleDirection = !through;
            int endCondition1 = through ? (int)swEndConditions_e.swEndCondThroughAll : (int)swEndConditions_e.swEndCondBlind;
            int endCondition2 = through ? (int)swEndConditions_e.swEndCondThroughAll : 0;
            bool cutDir = through ? false : ((direction == "forward") ^ (ctx.Custom && ctx.NormalFlipped));
            object created = fm.FeatureCut4(singleDirection, false, cutDir, endCondition1, endCondition2,
                depth / MmPerM, 0, false, false, false, false, 0, 0,
                false, false, false, false, false, true, true, false, false, false,
                (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
            return created as IFeature;
        }

        private IFeature AddRevolve(BuildState b, Dictionary<string, object> feature, out int sketchStatus, out int autoDimStatus)
        {
            Dictionary<string, object> plane = Dict(Field(feature, "plane"), "plane");
            Dictionary<string, object> profile = Dict(Field(feature, "profile"), "profile");
            Dictionary<string, object> axis = Dict(Field(feature, "axis"), "axis");
            string axisDirection = Str(axis, "direction", "v");
            double axisPosition = Num(axis, "position", 0);
            SketchContext ctx = BeginFeatureSketch(b, plane);
            double[] bounds = GeometryBounds("", profile);
            ISketchManager sm = b.Doc.SketchManager as ISketchManager;
            double pad = Math.Max(1, Math.Max(bounds[1] - bounds[0], bounds[3] - bounds[2]) * 0.2);
            double[] c1, c2;
            if (axisDirection == "u")
            {
                c1 = MapContext(ctx, bounds[0] - pad, axisPosition);
                c2 = MapContext(ctx, bounds[1] + pad, axisPosition);
            }
            else
            {
                c1 = MapContext(ctx, axisPosition, bounds[2] - pad);
                c2 = MapContext(ctx, axisPosition, bounds[3] + pad);
            }
            object centerline = sm.CreateCenterLine(c1[0] / MmPerM, c1[1] / MmPerM, 0, c2[0] / MmPerM, c2[1] / MmPerM, 0);
            if (centerline == null) throw new BridgeError("SKETCH_FAILED", "创建旋转中心线失败。");
            AddProfileGeometry(b, ctx, profile);
            IFeature sketch = EndSketch(b, out sketchStatus, out autoDimStatus);
            ClearSelection(b.Doc);
            ISketchSegment segment = centerline as ISketchSegment;
            if (segment != null)
            {
                ISelectionMgr selection = b.Doc.SelectionManager as ISelectionMgr;
                SelectData data = selection.CreateSelectData() as SelectData;
                data.Mark = 16;
                if (!segment.Select4(false, data))
                    throw new BridgeError("SELECT_FAILED", "选不中旋转中心线。");
            }
            else
            {
                throw new BridgeError("SKETCH_FAILED", "旋转中心线不是草图线段。");
            }
            sketch.Select2(true, 2);
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            bool isCut = Str(feature, "operation", "boss") == "cut";
            bool reverse = Str(feature, "direction", "forward") == "reverse";
            double angle = Num(feature, "angle", 360) * Math.PI / 180.0;
            object created = fm.FeatureRevolve2(true, true, false, isCut, reverse, false,
                (int)swRevolveType_e.swRevolveTypeOneDirection, 0, angle, 0,
                false, false, 0, 0, 0, 0, 0, true, true, true);
            return created as IFeature;
        }

        private List<IEdge> GetSolidEdges(BuildState b, string featureId)
        {
            List<IBody2> bodies = new List<IBody2>();
            if (!string.IsNullOrEmpty(featureId))
            {
                IFeature feature;
                if (b.FeatureObjects.TryGetValue(featureId, out feature))
                {
                    try
                    {
                        IBody2 body = feature.GetBody() as IBody2;
                        if (body != null) bodies.Add(body);
                    }
                    catch { }
                }
            }
            if (bodies.Count == 0)
            {
                IPartDoc part = b.Doc as IPartDoc;
                object[] raw = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                if (raw != null)
                {
                    foreach (object bodyObj in raw)
                    {
                        IBody2 body = bodyObj as IBody2;
                        if (body != null) bodies.Add(body);
                    }
                }
            }
            List<IEdge> edges = new List<IEdge>();
            foreach (IBody2 body in bodies)
            {
                object[] rawEdges = body.GetEdges() as object[];
                if (rawEdges == null) continue;
                foreach (object edgeObj in rawEdges)
                {
                    IEdge edge = edgeObj as IEdge;
                    if (edge != null) edges.Add(edge);
                }
            }
            return edges;
        }

        private IFeature AddFillet(BuildState b, Dictionary<string, object> feature)
        {
            Dictionary<string, object> selector = Dict(Field(feature, "edges"), "edges");
            string featureId = Str(selector, "feature", null);
            string direction = Str(selector, "direction", null);
            bool circular = Bool(selector, "circular", false);
            double diameter = Num(selector, "diameter", 0);
            int expect = (int)Num(selector, "expect", 0);
            List<IEdge> all = GetSolidEdges(b, featureId);
            int skipped = 0;
            List<IEdge> matched = FilterEdges(all, direction, circular, diameter, ref skipped);
            if (matched.Count == 0 && !string.IsNullOrEmpty(featureId))
            {
                all = GetSolidEdges(b, null);
                matched = FilterEdges(all, direction, circular, diameter, ref skipped);
            }
            if (matched.Count == 0)
                throw new BridgeError("NO_EDGES", "没有找到符合条件的边（候选 " + all.Count + " 条）。");
            if (expect > 0 && matched.Count != expect)
                throw new BridgeError("EDGE_COUNT", "选边数量是 " + matched.Count + "，方案要求 " + expect + " 条。请改清楚选边条件后再试。");
            ClearSelection(b.Doc);
            ISelectionMgr selection = b.Doc.SelectionManager as ISelectionMgr;
            SelectData data = selection.CreateSelectData() as SelectData;
            data.Mark = 0;
            foreach (IEdge edge in matched)
            {
                if (!((IEntity)edge).Select4(true, data))
                    throw new BridgeError("SELECT_FAILED", "选不中圆角边。");
            }
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            // SolidWorks returns null when the optional array arguments are null.
            // 195 = propagate + uniform radius + attach edges + keep features.
            object created = fm.FeatureFillet3(195, Num(feature, "radius", 0) / MmPerM, 0, 0,
                (int)swFeatureFilletType_e.swFeatureFilletType_Simple, 0, 0,
                0, 0, 0, 0, 0, 0, 0);
            return created as IFeature;
        }

        private List<IEdge> FilterEdges(List<IEdge> all, string direction, bool circular, double diameter, ref int skipped)
        {
            List<IEdge> matched = new List<IEdge>();
            foreach (IEdge edge in all)
            {
                ICurve curve = null;
                try { curve = edge.GetCurve() as ICurve; } catch { }
                if (curve == null) { skipped++; continue; }
                bool isCircle = false;
                try { isCircle = curve.IsCircle(); } catch { }
                if (circular && !isCircle) { skipped++; continue; }
                if (circular)
                {
                    if (diameter > 0)
                    {
                        object cpObj = curve.CircleParams;
                        double[] cp = Doubles(cpObj, "circle");
                        if (cp.Length < 7 || Math.Abs(cp[6] * 2 * MmPerM - diameter) > 0.02) { skipped++; continue; }
                    }
                }
                if (!string.IsNullOrEmpty(direction))
                {
                    if (isCircle) { skipped++; continue; }
                    object lpObj = null;
                    try { lpObj = curve.LineParams; } catch { }
                    double[] lp = null;
                    if (lpObj != null) lp = Doubles(lpObj, "line");
                    double dx = 0, dy = 0, dz = 0;
                    if (lp != null && lp.Length >= 6)
                    {
                        // ICurve.LineParams = [root point xyz, direction xyz].
                        dx = lp[3]; dy = lp[4]; dz = lp[5];
                    }
                    else
                    {
                        ICurveParamData cp = null;
                        try { cp = edge.GetCurveParams3(); } catch { }
                        if (cp == null || cp.StartPoint == null || cp.EndPoint == null) { skipped++; continue; }
                        double[] sp = Doubles(cp.StartPoint, "start");
                        double[] ep = Doubles(cp.EndPoint, "end");
                        if (sp.Length < 3 || ep.Length < 3) { skipped++; continue; }
                        dx = ep[0] - sp[0]; dy = ep[1] - sp[1]; dz = ep[2] - sp[2];
                    }
                    double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (length < 1e-9) { skipped++; continue; }
                    double k = 0;
                    if (direction == "X") k = Math.Abs(dx / length);
                    else if (direction == "Y") k = Math.Abs(dy / length);
                    else if (direction == "Z") k = Math.Abs(dz / length);
                    if (k < 0.999) { skipped++; continue; }
                }
                matched.Add(edge);
            }
            return matched;
        }

        private IFeature AddLinearPattern(BuildState b, Dictionary<string, object> feature)
        {
            object[] targets = AsArray(Field(feature, "features"), "features");
            string direction = Str(feature, "direction", "X");
            int count = (int)Num(feature, "count", 2);
            double spacing = Num(feature, "spacing", 1);
            try { b.Doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView); } catch { }
            try { b.Doc.ViewZoomtofit2(); } catch { }
            ClearSelection(b.Doc);
            IModelDocExtension patternExt = b.Doc.Extension as IModelDocExtension;
            for (int ti = 0; ti < targets.Length; ti++)
            {
                IFeature f;
                if (!b.FeatureObjects.TryGetValue(Convert.ToString(targets[ti]), out f))
                    throw new BridgeError("NO_FEATURE", "找不到要阵列的特征 " + Convert.ToString(targets[ti]));
                if (!patternExt.SelectByID2(f.Name, "BODYFEATURE", 0, 0, 0, ti > 0, 4, null, 0))
                    throw new BridgeError("SELECT_FAILED", "选不中被阵列特征 " + Convert.ToString(targets[ti]));
            }
            IEdge directionEdge = null;
            double bestScore = double.MinValue;
            double[] bestMid = null;
            double[] axis = direction == "X" ? new double[] { 1, 0, 0 }
                : direction == "Y" ? new double[] { 0, 1, 0 } : new double[] { 0, 0, 1 };
            foreach (IEdge edge in GetSolidEdges(b, null))
            {
                ICurve curve = null;
                try { curve = edge.GetCurve() as ICurve; } catch { }
                if (curve == null) continue;
                bool isCircle = false;
                try { isCircle = curve.IsCircle(); } catch { }
                if (isCircle) continue;
                object lpObj = null;
                try { lpObj = curve.LineParams; } catch { }
                if (lpObj == null) continue;
                double[] lp = Doubles(lpObj, "line");
                if (lp.Length < 6) continue;
                double dx = lp[3], dy = lp[4], dz = lp[5];
                double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (len < 1e-9) continue;
                double dot = Math.Abs(dx * axis[0] + dy * axis[1] + dz * axis[2]) / len;
                if (dot < 0.999) continue;
                ICurveParamData cp = null;
                try { cp = edge.GetCurveParams3(); } catch { }
                if (cp == null || cp.StartPoint == null || cp.EndPoint == null) continue;
                double[] sp = Doubles(cp.StartPoint, "start");
                double[] ep = Doubles(cp.EndPoint, "end");
                if (sp.Length < 3 || ep.Length < 3) continue;
                double mx = (sp[0] + ep[0]) / 2, my = (sp[1] + ep[1]) / 2, mz = (sp[2] + ep[2]) / 2;
                double score = my + 0.01 * mz;
                if (score > bestScore)
                {
                    bestScore = score;
                    directionEdge = edge;
                    bestMid = new double[] { mx, my, mz };
                }
            }
            if (directionEdge == null || bestMid == null)
                throw new BridgeError("NO_DIRECTION_EDGE", "零件上没有沿 " + direction + " 方向的直边，做不了线性阵列。");
            if (!patternExt.SelectByID2("", "EDGE", bestMid[0], bestMid[1], bestMid[2], true, 1, null, 0))
                throw new BridgeError("SELECT_FAILED", "选不中线性阵列方向边。");
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            object created = fm.FeatureLinearPattern4(count, spacing / MmPerM, 1, 0, false, false,
                "", "", false, false, false, false, false, false, false, false, false, false, 0, 0);
            return created as IFeature;
        }

        private IFeature CreateAxis(BuildState b, string axisName)
        {
            string n1, n2;
            if (axisName == "X") { n1 = "Front"; n2 = "Top"; }
            else if (axisName == "Y") { n1 = "Front"; n2 = "Right"; }
            else { n1 = "Top"; n2 = "Right"; }
            ClearSelection(b.Doc);
            if (!SelectPlaneByName(b.Doc, b.BasePlaneNames[n1]))
                throw new BridgeError("PLANE_SELECT_FAILED", "选不中 " + n1 + " 基准面来创建参考轴。");
            IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
            if (!ext.SelectByID2(b.BasePlaneNames[n2], "PLANE", 0, 0, 0, true, 0, null, 0))
                throw new BridgeError("PLANE_SELECT_FAILED", "选不中 " + n2 + " 基准面来创建参考轴。");
            if (!b.Doc.InsertAxis2(true))
                throw new BridgeError("AXIS_CREATE_FAILED", "创建参考轴失败。");
            IFeature axis = FindLastFeatureOfType(b.Doc, "RefAxis");
            if (axis == null)
                throw new BridgeError("AXIS_CREATE_FAILED", "创建参考轴后找不到它。");
            return axis;
        }

        private IFeature AddCircularPattern(BuildState b, Dictionary<string, object> feature)
        {
            object[] targets = AsArray(Field(feature, "features"), "features");
            string axisName = Str(feature, "axis", "Z");
            int count = (int)Num(feature, "count", 2);
            IFeature axisFeature = CreateAxis(b, axisName);
            ClearSelection(b.Doc);
            IModelDocExtension patternExt = b.Doc.Extension as IModelDocExtension;
            for (int ti = 0; ti < targets.Length; ti++)
            {
                IFeature f;
                if (!b.FeatureObjects.TryGetValue(Convert.ToString(targets[ti]), out f))
                    throw new BridgeError("NO_FEATURE", "找不到要阵列的特征 " + Convert.ToString(targets[ti]));
                if (!patternExt.SelectByID2(f.Name, "BODYFEATURE", 0, 0, 0, ti > 0, 4, null, 0))
                    throw new BridgeError("SELECT_FAILED", "选不中被阵列特征 " + Convert.ToString(targets[ti]));
            }
            if (!patternExt.SelectByID2(axisFeature.Name, "AXIS", 0, 0, 0, true, 1, null, 0))
                throw new BridgeError("SELECT_FAILED", "选不中圆周阵列的参考轴。");
            IFeatureManager fm = b.Doc.FeatureManager as IFeatureManager;
            object created = fm.FeatureCircularPattern4(count, 2 * Math.PI, false, "", false, true, false);
            return created as IFeature;
        }

        private IFeature AddFeatureInternal(BuildState b, Dictionary<string, object> feature, out int sketchStatus, out int autoDimStatus)
        {
            sketchStatus = -1;
            autoDimStatus = 0;
            string kind = Str(feature, "kind", "");
            if (kind == "extrude") return AddExtrude(b, feature, out sketchStatus, out autoDimStatus);
            if (kind == "hole") return AddHole(b, feature, out sketchStatus, out autoDimStatus);
            if (kind == "revolve") return AddRevolve(b, feature, out sketchStatus, out autoDimStatus);
            if (kind == "fillet") return AddFillet(b, feature);
            if (kind == "pattern_linear") return AddLinearPattern(b, feature);
            if (kind == "pattern_circular") return AddCircularPattern(b, feature);
            throw new BridgeError("BAD_REQUEST", "不支持的建模操作 " + kind);
        }

        private double GetVolumeMm3(BuildState b)
        {
            IPartDoc part = b.Doc as IPartDoc;
            object raw = part.GetBodies2((int)swBodyType_e.swSolidBody, true);
            object[] bodies = raw as object[];
            double m3 = 0;
            if (bodies != null)
            {
                foreach (object bodyObj in bodies)
                {
                    IBody2 body = bodyObj as IBody2;
                    if (body == null) continue;
                    try
                    {
                        object mp = body.GetMassProperties(1.0);
                        double[] values = mp as double[];
                        object[] objects = mp as object[];
                        if (values != null && values.Length > 3) m3 += values[3];
                        else if (objects != null && objects.Length > 3) m3 += Convert.ToDouble(objects[3]);
                    }
                    catch (Exception ex) { Log("mass properties failed: " + ex.Message); }
                }
            }
            return m3 * CubicMmPerCubicM;
        }

        private int GetBodyCount(BuildState b)
        {
            IPartDoc part = b.Doc as IPartDoc;
            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            return bodies == null ? 0 : bodies.Length;
        }

        private object Metrics(BuildState b)
        {
            if (b.Kind == "assembly") return AssemblyMetrics(b);
            int bodyCount = GetBodyCount(b);
            double[] bbox = new double[] { 0, 0, 0, 0, 0, 0 };
            if (bodyCount > 0)
            {
                try
                {
                    IPartDoc part = b.Doc as IPartDoc;
                    object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                    bool any = false;
                    if (bodies != null)
                    {
                        foreach (object bodyObj in bodies)
                        {
                            IBody2 body = bodyObj as IBody2;
                            if (body == null) continue;
                            double[] raw = ReadVector6(body.GetBodyBox(), "body box");
                            if (!any)
                            {
                                for (int i = 0; i < 6; i++) bbox[i] = raw[i] * MmPerM;
                                any = true;
                            }
                            else
                            {
                                for (int i = 0; i < 3; i++)
                                {
                                    double min = raw[i] * MmPerM;
                                    double max = raw[i + 3] * MmPerM;
                                    if (min < bbox[i]) bbox[i] = min;
                                    if (max > bbox[i + 3]) bbox[i + 3] = max;
                                }
                            }
                        }
                    }
                    if (any) for (int i = 0; i < 6; i++) bbox[i] = Round(bbox[i], 4);
                }
                catch (Exception ex) { Log("bounding box failed: " + ex.Message); }
            }
            Dictionary<string, object> metrics = new Dictionary<string, object>();
            metrics["bodyCount"] = bodyCount;
            metrics["bbox"] = new Dictionary<string, object>
            {
                {"min", new object[] { bbox[0], bbox[1], bbox[2] }},
                {"max", new object[] { bbox[3], bbox[4], bbox[5] }}
            };
            metrics["volume"] = Round(GetVolumeMm3(b), 3);
            return metrics;
        }

        private void Activate(BuildState b)
        {
            if (b == null) throw new BridgeError("NO_BUILD", "找不到建模批次。");
            if (b.Doc == null) throw new BridgeError("NO_DOC", "建模零件已经不在 SolidWorks 里。");
            int errors = 0;
            try
            {
                object active = app.ActivateDoc3(b.Title, false, 0, ref errors);
                if (active == null) throw new BridgeError("ACTIVATE_FAILED", "无法激活零件文档：" + b.Title);
            }
            catch (BridgeError) { throw; }
            catch (Exception ex)
            {
                throw new BridgeError("ACTIVATE_FAILED", "无法激活零件文档：" + ex.Message);
            }
        }

        private void SaveCopy(BuildState b, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            int errors = 0, warnings = 0;
            IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
            int options = (int)swSaveAsOptions_e.swSaveAsOptions_Silent |
                          (int)swSaveAsOptions_e.swSaveAsOptions_Copy;
            bool ok = ext.SaveAs3(path, 0, options, null, null, ref errors, ref warnings);
            if (!ok) throw new BridgeError("CHECKPOINT_FAILED", "保存检查点失败（错误 " + errors + "，警告 " + warnings + "）。");
        }

        private void SaveDirect(BuildState b, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            int errors = 0, warnings = 0;
            IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
            bool ok = ext.SaveAs3(path, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            if (!ok) throw new BridgeError("SAVE_FAILED", "保存 " + Path.GetFileName(path) + " 失败（错误 " + errors + "，警告 " + warnings + "）。");
        }

        private IFeature RequireFeature(object created, string step)
        {
            IFeature feature = created as IFeature;
            if (feature == null)
                throw new BridgeError("FEATURE_FAILED", "SolidWorks 没有返回特征对象。", step, false);
            return feature;
        }

        private void CheckFeature(BuildState b, IFeature feature, string step)
        {
            bool warning = false;
            int error = 0;
            try { error = feature.GetErrorCode2(out warning); }
            catch { }
            if (error != 0 && !warning)
                throw new BridgeError("FEATURE_FAILED", "特征创建后带有错误码 " + error + "。", step, false);
        }

        private ComponentState FindComponent(BuildState b, string id)
        {
            foreach (ComponentState component in b.Components)
            {
                if (component.Id == id)
                    return component;
            }
            throw new BridgeError("COMPONENT_NOT_FOUND", "找不到组件 " + id + "。");
        }

        private object ComponentInfo(ComponentState component)
        {
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["id"] = component.Id;
            item["label"] = component.Label;
            item["file"] = component.File;
            item["swName"] = component.SwName;
            bool fixedNow = component.Fixed;
            try { fixedNow = component.Component.IsFixed(); } catch { }
            item["fixed"] = fixedNow;
            try
            {
                object raw = component.Component.GetBox(false, false);
                if (raw != null)
                {
                    double[] box = ReadVector6(raw, "component box");
                    item["bbox"] = new Dictionary<string, object>
                    {
                        {"min", new object[] { Round(box[0] * MmPerM, 4), Round(box[1] * MmPerM, 4), Round(box[2] * MmPerM, 4) }},
                        {"max", new object[] { Round(box[3] * MmPerM, 4), Round(box[4] * MmPerM, 4), Round(box[5] * MmPerM, 4) }}
                    };
                }
            }
            catch (Exception ex) { Log("component inspect box failed: " + ex.Message); }
            return item;
        }

        private object ComponentList(BuildState b)
        {
            List<object> list = new List<object>();
            foreach (ComponentState component in b.Components)
                list.Add(ComponentInfo(component));
            return list.ToArray();
        }

        private object MateInfo(MateState mate)
        {
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["id"] = mate.Id;
            item["label"] = mate.Label;
            item["type"] = mate.Type;
            item["status"] = mate.Status;
            item["swName"] = mate.SwName;
            item["error"] = mate.Error;
            return item;
        }

        private object MateList(BuildState b)
        {
            List<object> list = new List<object>();
            foreach (MateState mate in b.Mates)
                list.Add(MateInfo(mate));
            return list.ToArray();
        }

        private object DrawingViewList(BuildState b)
        {
            List<object> list = new List<object>();
            foreach (DrawingViewState view in b.DrawingViews)
            {
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["id"] = view.Id;
                item["label"] = view.Label;
                item["kind"] = view.Kind;
                item["orientation"] = view.Orientation;
                item["position"] = view.PositionMm;
                try { item["name"] = view.View.Name; } catch { }
                list.Add(item);
            }
            return list.ToArray();
        }

        private object DrawingMetrics(BuildState b)
        {
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            Dictionary<string, object> metrics = new Dictionary<string, object>();
            metrics["viewCount"] = b.DrawingViews.Count;
            metrics["sectionCount"] = b.DrawingViews.FindAll(v => v.Kind == "section").Count;
            metrics["sheetCount"] = 0;
            try { metrics["sheetCount"] = drawing == null ? 0 : drawing.GetSheetCount(); } catch { }
            metrics["bomRows"] = b.BomRows;
            metrics["balloonCount"] = b.BalloonCount;
            metrics["dimensionCount"] = b.DimensionCount;
            metrics["noteCount"] = b.NoteCount;
            return metrics;
        }

        private object AssemblyMetrics(BuildState b)
        {
            double[] bbox = new double[] { 0, 0, 0, 0, 0, 0 };
            bool any = false;
            IMathUtility math = app == null ? null : app.GetMathUtility() as IMathUtility;
            foreach (ComponentState component in b.Components)
            {
                try
                {
                    IBody2 body = component.Component.GetBody() as IBody2;
                    if (body == null || math == null) continue;
                    double[] box = ReadVector6(body.GetBodyBox(), "body box");
                    MathTransform transform = component.Component.Transform2 as MathTransform;
                    if (transform == null) continue;
                    for (int xi = 0; xi < 2; xi++)
                    {
                        for (int yi = 0; yi < 2; yi++)
                        {
                            for (int zi = 0; zi < 2; zi++)
                            {
                                double[] local = new double[]
                                {
                                    box[xi == 0 ? 0 : 3],
                                    box[yi == 0 ? 1 : 4],
                                    box[zi == 0 ? 2 : 5]
                                };
                                IMathPoint point = math.CreatePoint(local) as IMathPoint;
                                if (point == null) continue;
                                point = point.MultiplyTransform(transform) as IMathPoint;
                                if (point == null) continue;
                                double[] world = MathArray(point.ArrayData);
                                if (!any)
                                {
                                    for (int i = 0; i < 3; i++)
                                    {
                                        bbox[i] = world[i] * MmPerM;
                                        bbox[i + 3] = world[i] * MmPerM;
                                    }
                                    any = true;
                                }
                                else
                                {
                                    for (int i = 0; i < 3; i++)
                                    {
                                        double value = world[i] * MmPerM;
                                        if (value < bbox[i]) bbox[i] = value;
                                        if (value > bbox[i + 3]) bbox[i + 3] = value;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { Log("component body box failed: " + ex.Message); }
            }
            Dictionary<string, object> metrics = new Dictionary<string, object>();
            metrics["componentCount"] = b.Components.Count;
            metrics["mateCount"] = b.AppliedMates;
            metrics["bbox"] = new Dictionary<string, object>
            {
                {"min", new object[] { Round(bbox[0], 4), Round(bbox[1], 4), Round(bbox[2], 4) }},
                {"max", new object[] { Round(bbox[3], 4), Round(bbox[4], 4), Round(bbox[5], 4) }}
            };
            return metrics;
        }

        private static double[] NormalizeVector(double[] vector)
        {
            double length = Math.Sqrt(vector[0] * vector[0] + vector[1] * vector[1] + vector[2] * vector[2]);
            if (length < 1e-12) return new double[] { 0, 0, 0 };
            return new double[] { vector[0] / length, vector[1] / length, vector[2] / length };
        }

        private MateRefState ResolveMateRef(BuildState b, Dictionary<string, object> refDict, int index, string mateId)
        {
            string componentId = Str(refDict, "component", "");
            ComponentState component = FindComponent(b, componentId);
            IComponent2 comp = component.Component as IComponent2;
            object planeObj = Field(refDict, "plane");
            if (planeObj != null)
            {
                string planeName = Convert.ToString(planeObj);
                IFeature feature = comp.FeatureByName(planeName) as IFeature;
                if (feature == null) throw new BridgeError("MATE_REF_NOT_FOUND", "组件 " + component.Label + " 里找不到参考平面 " + planeName + "。");
                string type = feature.GetTypeName2();
                if (type != "RefPlane") throw new BridgeError("MATE_REF_FAILED", "组件 " + component.Label + " 的 " + planeName + " 不是参考平面。");
                return new MateRefState { Component = component, Feature = feature, Kind = "plane" };
            }
            object bodyObj = null;
            try { bodyObj = comp.GetBody(); }
            catch (Exception ex) { throw new BridgeError("MATE_REF_FAILED", "读取组件 " + component.Label + " 的实体失败：" + ex.Message); }
            IBody2 body = bodyObj as IBody2;
            if (body == null) throw new BridgeError("MATE_REF_FAILED", "组件 " + component.Label + " 没有可用的实体。");
            object faceObj = Field(refDict, "face");
            if (faceObj != null)
            {
                Dictionary<string, object> face = Dict(faceObj, "face");
                double[] normal = NormalizeVector(MathArray(Field(face, "normal")));
                double[] point = MathArray(Field(face, "point"));
                double tolerance = Num(face, "tolerance", 0.1);
                bool hasArea = Field(face, "area") != null;
                double area = hasArea ? Num(face, "area", 0.0) : 0.0;
                double areaTolerance = Num(face, "areaTolerance", 0.1);
                List<IFace2> matches = new List<IFace2>();
                object[] faces = body.GetFaces() as object[];
                if (faces != null)
                {
                    foreach (object fo in faces)
                    {
                        IFace2 candidate = fo as IFace2;
                        if (candidate == null) continue;
                        ISurface surface = candidate.GetSurface() as ISurface;
                        if (surface == null || !surface.IsPlane()) continue;
                        double[] pp = MathArray(surface.PlaneParams);
                        if (pp == null || pp.Length < 6) continue;
                        double[] fn = NormalizeVector(new double[] { pp[0], pp[1], pp[2] });
                        double dot = fn[0] * normal[0] + fn[1] * normal[1] + fn[2] * normal[2];
                        if (dot < 0.999) continue;
                        double dx = point[0] - pp[3] * MmPerM;
                        double dy = point[1] - pp[4] * MmPerM;
                        double dz = point[2] - pp[5] * MmPerM;
                        double distance = Math.Abs(dx * normal[0] + dy * normal[1] + dz * normal[2]);
                        if (distance > tolerance) continue;
                        if (hasArea)
                        {
                            double actualArea = candidate.GetArea() * 1000000.0;
                            if (Math.Abs(actualArea - area) > areaTolerance) continue;
                        }
                        matches.Add(candidate);
                    }
                }
                if (matches.Count != 1)
                    throw new BridgeError("MATE_REF_AMBIGUOUS", "组件 " + component.Label + " 的平面引用匹配到 " + matches.Count + " 个面，需要唯一匹配。");
                return new MateRefState { Component = component, Entity = matches[0] as IEntity, Kind = "face" };
            }
            object cylinderObj = Field(refDict, "cylindricalFace");
            if (cylinderObj != null)
            {
                Dictionary<string, object> cylinder = Dict(cylinderObj, "cylindricalFace");
                double diameter = Num(cylinder, "diameter", 0.0);
                double tolerance = Num(cylinder, "tolerance", 0.1);
                double[] wantedCenter = Field(cylinder, "center") == null ? null : MathArray(Field(cylinder, "center"));
                double[] wantedAxis = Field(cylinder, "axis") == null ? null : NormalizeVector(MathArray(Field(cylinder, "axis")));
                bool hasArea = Field(cylinder, "area") != null;
                double area = hasArea ? Num(cylinder, "area", 0.0) : 0.0;
                double areaTolerance = Num(cylinder, "areaTolerance", 0.1);
                List<IFace2> matches = new List<IFace2>();
                object[] faces = body.GetFaces() as object[];
                if (faces != null)
                {
                    foreach (object fo in faces)
                    {
                        IFace2 candidate = fo as IFace2;
                        if (candidate == null) continue;
                        ISurface surface = candidate.GetSurface() as ISurface;
                        if (surface == null || !surface.IsCylinder()) continue;
                        double[] cp = MathArray(surface.CylinderParams);
                        if (cp == null || cp.Length < 7) continue;
                        double actualDiameter = cp[6] * 2 * MmPerM;
                        if (Math.Abs(actualDiameter - diameter) > tolerance) continue;
                        if (wantedCenter != null)
                        {
                            double dx = cp[0] * MmPerM - wantedCenter[0];
                            double dy = cp[1] * MmPerM - wantedCenter[1];
                            double dz = cp[2] * MmPerM - wantedCenter[2];
                            if (Math.Sqrt(dx * dx + dy * dy + dz * dz) > tolerance) continue;
                        }
                        if (wantedAxis != null)
                        {
                            double[] actualAxis = NormalizeVector(new double[] { cp[3], cp[4], cp[5] });
                            double dot = Math.Abs(actualAxis[0] * wantedAxis[0] + actualAxis[1] * wantedAxis[1] + actualAxis[2] * wantedAxis[2]);
                            if (dot < 0.999) continue;
                        }
                        if (hasArea)
                        {
                            double actualArea = candidate.GetArea() * 1000000.0;
                            if (Math.Abs(actualArea - area) > areaTolerance) continue;
                        }
                        matches.Add(candidate);
                    }
                }
                if (matches.Count != 1)
                    throw new BridgeError("MATE_REF_AMBIGUOUS", "组件 " + component.Label + " 的圆柱面引用匹配到 " + matches.Count + " 个面，需要唯一匹配。");
                return new MateRefState { Component = component, Entity = matches[0] as IEntity, Kind = "cylindricalFace" };
            }
            object circleObj = Field(refDict, "circularEdge");
            if (circleObj != null)
            {
                Dictionary<string, object> circle = Dict(circleObj, "circularEdge");
                double diameter = Num(circle, "diameter", 0.0);
                double tolerance = Num(circle, "tolerance", 0.1);
                double[] wantedCenter = Field(circle, "center") == null ? null : MathArray(Field(circle, "center"));
                double[] wantedAxis = Field(circle, "axis") == null ? null : NormalizeVector(MathArray(Field(circle, "axis")));
                List<IEdge> matches = new List<IEdge>();
                object[] edges = body.GetEdges() as object[];
                if (edges != null)
                {
                    foreach (object eo in edges)
                    {
                        IEdge candidate = eo as IEdge;
                        if (candidate == null) continue;
                        ICurve curve = candidate.GetCurve() as ICurve;
                        if (curve == null || !curve.IsCircle()) continue;
                        double[] cp = MathArray(curve.CircleParams);
                        if (cp == null || cp.Length < 7) continue;
                        double actualDiameter = cp[6] * 2 * MmPerM;
                        if (Math.Abs(actualDiameter - diameter) > tolerance) continue;
                        if (wantedCenter != null)
                        {
                            double dx = cp[0] * MmPerM - wantedCenter[0];
                            double dy = cp[1] * MmPerM - wantedCenter[1];
                            double dz = cp[2] * MmPerM - wantedCenter[2];
                            if (Math.Sqrt(dx * dx + dy * dy + dz * dz) > tolerance) continue;
                        }
                        if (wantedAxis != null)
                        {
                            double[] actualAxis = NormalizeVector(new double[] { cp[3], cp[4], cp[5] });
                            double dot = Math.Abs(actualAxis[0] * wantedAxis[0] + actualAxis[1] * wantedAxis[1] + actualAxis[2] * wantedAxis[2]);
                            if (dot < 0.999) continue;
                        }
                        matches.Add(candidate);
                    }
                }
                if (matches.Count != 1)
                    throw new BridgeError("MATE_REF_AMBIGUOUS", "组件 " + component.Label + " 的圆边引用匹配到 " + matches.Count + " 条边，需要唯一匹配。");
                return new MateRefState { Component = component, Entity = matches[0] as IEntity, Kind = "circularEdge" };
            }
            throw new BridgeError("MATE_REF_FAILED", "配合 " + mateId + " 的第 " + (index + 1) + " 个引用没有 plane、face、circularEdge 或 cylindricalFace。");
        }

        private bool SelectMateRef(MateRefState reference, bool append, SelectData data)
        {
            if (reference == null) return false;
            if (reference.Entity != null) return ((IEntity)reference.Entity).Select4(append, data);
            if (reference.Feature != null) return reference.Feature.Select2(append, 0);
            return false;
        }

        public object BeginAssembly(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            if (buildId == "") throw new BridgeError("BAD_REQUEST", "buildId 不能为空");
            if (builds.ContainsKey(buildId)) throw new BridgeError("BUILD_EXISTS", "这个装配批次已经存在。");
            string assemblyTemplate = FindAssemblyTemplate(Str(p, "assemblyTemplate", null));
            if (string.IsNullOrEmpty(assemblyTemplate))
                throw new BridgeError("NO_TEMPLATE", "找不到装配体模板。请在插件配置里填写 assemblyTemplate。");
            Connect(Str(p, "solidworksExecutable", null), true);
            object created = null;
            try { created = app.NewDocument(assemblyTemplate, 0, 0, 0); }
            catch (Exception ex) { throw new BridgeError("NEW_ASSEMBLY_FAILED", "新建装配体失败：" + ex.Message); }
            IModelDoc2 doc = created as IModelDoc2;
            IAssemblyDoc assy = doc as IAssemblyDoc;
            if (doc == null || assy == null) throw new BridgeError("NEW_ASSEMBLY_FAILED", "SolidWorks 没有创建出装配体。");
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitSystem, (int)swUnitSystem_e.swUnitSystem_MMGS); }
            catch (Exception ex) { Log("unit setting failed: " + ex.Message); }
            BuildState b = new BuildState();
            b.Id = buildId;
            b.Kind = "assembly";
            b.Name = Str(p, "assemblyName", "assembly");
            b.Doc = doc;
            b.Assembly = assy;
            b.Title = doc.GetTitle();
            try { b.CurrentPath = doc.GetPathName(); } catch { }
            b.CheckpointDir = Str(p, "checkpointDir", null);
            b.StagingDir = Str(p, "stagingDir", null);
            Activate(b);

            object componentsObj = Field(p, "components");
            object[] componentArray = componentsObj == null ? new object[0] : AsArray(componentsObj, "components");
            for (int i = 0; i < componentArray.Length; i++)
            {
                Dictionary<string, object> item = Dict(componentArray[i], "components[" + i + "]");
                string id = Str(item, "id", "");
                string label = Str(item, "label", id);
                string file = Str(item, "file", "");
                if (!File.Exists(file)) throw new BridgeError("COMPONENT_NOT_FOUND", "找不到装配零件：" + file);
                IModelDoc2 loadedPart = app.GetOpenDocumentByName(file) as IModelDoc2;
                if (loadedPart == null)
                {
                    int openErrors = 0, openWarnings = 0;
                    try
                    {
                        loadedPart = app.OpenDoc6(file, (int)swDocumentTypes_e.swDocPART,
                            (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openErrors, ref openWarnings) as IModelDoc2;
                    }
                    catch (Exception ex) { throw new BridgeError("COMPONENT_OPEN_FAILED", "先打开组件 " + label + " 失败：" + ex.Message); }
                    if (loadedPart == null)
                        throw new BridgeError("COMPONENT_OPEN_FAILED", "先打开组件 " + label + " 失败（错误 " + openErrors + "，警告 " + openWarnings + "）。");
                }
                Activate(b);
                double x = 0, y = 0, z = 0;
                if (Field(item, "position") != null)
                {
                    double[] position = MathArray(Field(item, "position"));
                    if (position.Length >= 3)
                    {
                        x = position[0] / MmPerM;
                        y = position[1] / MmPerM;
                        z = position[2] / MmPerM;
                    }
                }
                int beforeCount = assy.GetComponentCount(true);
                Component2 comp = null;
                int after5 = beforeCount;
                int after4 = beforeCount;
                try { comp = assy.AddComponent5(file, 0, "", false, "", x, y, z); }
                catch (Exception ex) { throw new BridgeError("COMPONENT_INSERT_FAILED", "插入组件 " + label + " 失败：" + ex.Message); }
                after5 = assy.GetComponentCount(true);
                if (comp == null)
                {
                    object[] inserted = assy.GetComponents(true) as object[];
                    if (inserted != null && inserted.Length > beforeCount)
                        comp = inserted[inserted.Length - 1] as Component2;
                }
                if (comp == null)
                {
                    try { comp = assy.AddComponent4(file, "", x, y, z); }
                    catch (Exception ex) { throw new BridgeError("COMPONENT_INSERT_FAILED", "插入组件 " + label + " 失败：" + ex.Message); }
                    after4 = assy.GetComponentCount(true);
                    if (comp == null)
                    {
                        object[] inserted = assy.GetComponents(true) as object[];
                        if (inserted != null && inserted.Length > beforeCount)
                            comp = inserted[inserted.Length - 1] as Component2;
                    }
                }
                if (comp == null) throw new BridgeError("COMPONENT_INSERT_FAILED", "SolidWorks 没有插入组件 " + label + "（插入前 " + beforeCount + " 个，AddComponent5 后 " + after5 + " 个，AddComponent4 后 " + after4 + " 个）。");
                try { comp.Name2 = label; } catch (Exception ex) { Log("component rename failed: " + ex.Message); }
                bool fixedWanted = Bool(item, "fixed", false);
                try
                {
                    b.Doc.ClearSelection2(true);
                    ISelectionMgr selection = b.Doc.SelectionManager as ISelectionMgr;
                    SelectData data = selection.CreateSelectData() as SelectData;
                    bool selected = false;
                    try { selected = comp.Select4(false, data, false); } catch { }
                    if (!selected) { try { selected = comp.Select2(false, 0); } catch { } }
                    if (selected)
                    {
                        if (fixedWanted) assy.FixComponent();
                        else assy.UnfixComponent();
                    }
                    b.Doc.ClearSelection2(true);
                }
                catch (Exception ex) { Log("component fixing failed: " + ex.Message); }
                ComponentState state = new ComponentState();
                state.Id = id;
                state.Label = label;
                state.File = file;
                state.Fixed = fixedWanted;
                state.Component = comp;
                try { state.SwName = comp.Name2; } catch { state.SwName = label; }
                b.Components.Add(state);
            }
            try { assy.ResolveAllLightweight(); } catch (Exception ex) { Log("resolve lightweight failed: " + ex.Message); }

            object matesObj = Field(p, "mates");
            object[] mateArray = matesObj == null ? new object[0] : AsArray(matesObj, "mates");
            for (int i = 0; i < mateArray.Length; i++)
            {
                Dictionary<string, object> item = Dict(mateArray[i], "mates[" + i + "]");
                string id = Str(item, "id", "mate_" + i);
                string label = Str(item, "label", id);
                string type = Str(item, "type", "");
                object[] refs = AsArray(Field(item, "refs"), "mates[" + i + "].refs");
                if (refs.Length != 2) throw new BridgeError("BAD_REQUEST", "配合 " + label + " 必须正好有两个引用。");
                MateState mate = new MateState();
                mate.Id = id;
                mate.Label = label;
                mate.Type = type;
                mate.MateType = type == "concentric"
                    ? (int)swMateType_e.swMateCONCENTRIC
                    : type == "distance" ? (int)swMateType_e.swMateDISTANCE : (int)swMateType_e.swMateCOINCIDENT;
                mate.Align = Str(item, "align", "aligned") == "antialigned"
                    ? (int)swMateAlign_e.swMateAlignANTI_ALIGNED
                    : (int)swMateAlign_e.swMateAlignALIGNED;
                mate.Flip = Bool(item, "flip", false);
                mate.Distance = Num(item, "distance", 0.0) / MmPerM;
                mate.RefADef = Dict(refs[0], "mates[" + i + "].refs[0]");
                mate.RefBDef = Dict(refs[1], "mates[" + i + "].refs[1]");
                b.Mates.Add(mate);
            }

            builds[buildId] = b;
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = b.Id;
            result["kind"] = "assembly";
            result["title"] = b.Title;
            result["assemblyName"] = b.Name;
            result["template"] = assemblyTemplate;
            result["units"] = "mm";
            result["components"] = ComponentList(b);
            result["componentCount"] = b.Components.Count;
            result["mateCount"] = b.Mates.Count;
            return result;
        }

        public object BeginDrawing(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            if (buildId == "") throw new BridgeError("BAD_REQUEST", "buildId 不能为空");
            if (builds.ContainsKey(buildId)) throw new BridgeError("BUILD_EXISTS", "这个工程图批次已经存在。");
            string sourcePath = Str(p, "sourcePath", null);
            string templatePath = FindTemplate(true, Str(p, "drawingTemplate", null));
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
                throw new BridgeError("SOURCE_NOT_FOUND", "找不到工程图源装配体：" + sourcePath);
            if (string.IsNullOrEmpty(templatePath) || !File.Exists(templatePath))
                throw new BridgeError("NO_TEMPLATE", "找不到工程图模板。");
            Connect(Str(p, "solidworksExecutable", null), true);
            object created = null;
            try { created = app.NewDocument(templatePath, 0, 0, 0); }
            catch (Exception ex) { throw new BridgeError("NEW_DRAWING_FAILED", "新建工程图失败：" + ex.Message); }
            IModelDoc2 doc = created as IModelDoc2;
            IDrawingDoc drawing = doc as IDrawingDoc;
            if (doc == null || drawing == null) throw new BridgeError("NEW_DRAWING_FAILED", "SolidWorks 没有创建出工程图。");
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitSystem, (int)swUnitSystem_e.swUnitSystem_MMGS); }
            catch (Exception ex) { Log("drawing unit setting failed: " + ex.Message); }
            ApplyTeacherDrawingSettings(doc);
            BuildState b = new BuildState();
            b.Id = buildId;
            b.Kind = "drawing";
            b.Name = Str(p, "name", "drawing");
            b.Doc = doc;
            b.SourcePath = sourcePath;
            b.TemplatePath = templatePath;
            b.Title = doc.GetTitle();
            try { b.CurrentPath = doc.GetPathName(); } catch { }
            b.CheckpointDir = Str(p, "checkpointDir", null);
            b.StagingDir = Str(p, "stagingDir", null);
            Activate(b);
            builds[buildId] = b;
            return new Dictionary<string, object>
            {
                { "buildId", buildId },
                { "kind", "drawing" },
                { "title", b.Title },
                { "name", b.Name },
                { "sourcePath", sourcePath },
                { "template", templatePath }
            };
        }

        public object CreateDrawingTemplate(Dictionary<string, object> p)
        {
            string sourceTemplate = Str(p, "sourceTemplate", null);
            string outputTemplate = Str(p, "outputTemplate", null);
            if (string.IsNullOrEmpty(sourceTemplate) || !File.Exists(sourceTemplate))
                throw new BridgeError("NO_TEMPLATE", "找不到源工程图模板：" + sourceTemplate);
            if (string.IsNullOrEmpty(outputTemplate))
                throw new BridgeError("BAD_REQUEST", "缺少 outputTemplate");
            Connect(Str(p, "solidworksExecutable", null), true);
            object created = null;
            try { created = app.NewDocument(sourceTemplate, 0, 0, 0); }
            catch (Exception ex) { throw new BridgeError("TEMPLATE_FAILED", "从模板新建图纸失败：" + ex.Message); }
            IModelDoc2 doc = created as IModelDoc2;
            if (doc == null) throw new BridgeError("TEMPLATE_FAILED", "SolidWorks 没有创建出图纸。");
            try
            {
                ApplyTeacherDrawingSettings(doc);
                RelabelTemplateMass(doc);
                Directory.CreateDirectory(Path.GetDirectoryName(outputTemplate));
                int errors = 0, warnings = 0;
                bool saved = ((IModelDocExtension)doc.Extension).SaveAs3(outputTemplate, 0,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
                if (!saved) throw new BridgeError("TEMPLATE_FAILED", "保存模板失败（错误 " + errors + "，警告 " + warnings + "）。");
            }
            finally { try { app.CloseDoc(doc.GetTitle()); } catch { } }
            return new Dictionary<string, object>
            {
                { "sourceTemplate", sourceTemplate },
                { "outputTemplate", outputTemplate }
            };
        }

        private void RelabelTemplateMass(IModelDoc2 doc)
        {
            IDrawingDoc drawing = doc as IDrawingDoc;
            if (drawing == null) return;
            try
            {
                drawing.EditTemplate();
                try
                {
                    doc.ClearSelection2(true);
                    doc.Extension.SelectAll();
                    ISelectionMgr selection = doc.SelectionManager as ISelectionMgr;
                    int count = selection == null ? 0 : selection.GetSelectedObjectCount2(0);
                    for (int i = 0; i < count; i++)
                    {
                        INote note = selection.GetSelectedObject6(i, 0) as INote;
                        if (note == null) continue;
                        string text = "";
                        try { text = note.GetText().Trim(); } catch { }
                        if (text == "重量") { try { note.SetText("质量"); } catch { } }
                    }
                }
                finally { drawing.EditSheet(); }
            }
            catch { }
        }

        private void ApplyTeacherDrawingSettings(IModelDoc2 doc)
        {
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDrawingProjectionType, (int)swDrawingProjectionType_e.swDrawing1stAngleProjection); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard, (int)swDetailingStandard_e.swDetailingStandardGB); } catch { }
            try { doc.SetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDetailingDimensionStandardName, "GB"); } catch { }
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingNoteTextFormat, "汉仪长仿宋体", 3.5);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingAnnotationTextFormat, "汉仪长仿宋体", 3.5);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat, "Arial", 3.5);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingBalloonTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingDatumTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingGeometricToleranceTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingSurfaceFinishTextFormat, "Arial", 2.5);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingViewTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingSectionLabelNameTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingSectionLabelLabelTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingSectionLabelScaleTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingAuxiliaryLabelTextFormat, "Arial", 5.0);
            ApplyDrawingTextFormat(doc, swUserPreferenceTextFormat_e.swDetailingDetailLabelTextFormat, "Arial", 5.0);
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingNoteFontHeight, 0.0035); } catch { }
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingDimFontHeight, 0.0035); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingArrowStyleForDimensions, (int)swArrowStyle_e.swCLOSED_ARROWHEAD); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingLinearDimPrecision, 0); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingAltLinearDimPrecision, 3); } catch { }
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingWitnessLineGap, 0.0); } catch { }
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingWitnessLineExtension, 0.002); } catch { }
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingCenterlineExtension, 0.005); } catch { }
            try { doc.SetUserPreferenceDoubleValue((int)swUserPreferenceDoubleValue_e.swDetailingCenterMarkSize, 0.005); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingBalloonStyle, (int)swBalloonStyle_e.swBS_Underline); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingBalloonFit, (int)swBalloonFit_e.swBF_2Chars); } catch { }
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDetailingAutoBalloonLayout, 1); } catch { }
            try { doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingBalloonsDisplayWithBentLeader, true); } catch { }
            try { doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingNotesDisplayWithBentLeader, true); } catch { }
            try { doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingAnnotationUseBentLeaders, true); } catch { }
        }

        private void ApplyDrawingTextFormat(IModelDoc2 doc, swUserPreferenceTextFormat_e which, string typeface, double heightMm)
        {
            try
            {
                TextFormat format = doc.GetUserPreferenceTextFormat((int)which) as TextFormat;
                if (format == null) return;
                format.TypeFaceName = typeface;
                format.CharHeight = heightMm / MmPerM;
                doc.SetUserPreferenceTextFormat((int)which, format);
            }
            catch (Exception ex) { Log("drawing text format failed (" + which + "): " + ex.Message); }
        }

        public object AddDrawingView(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以添加工程图视图。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string id = Str(p, "id", "view_" + b.DrawingViews.Count);
            string orientation = Str(p, "orientation", "*Top");
            string label = Str(p, "label", null);
            double[] position = Point2(Field(p, "position"), "position");
            View view = null;
            List<string> attempts = new List<string>();
            attempts.Add(orientation);
            if (orientation == "*Top") { attempts.Add("*上视"); attempts.Add("*俯视"); }
            else if (orientation == "*Front") { attempts.Add("*前视"); attempts.Add("*主视"); }
            else if (orientation == "*Left") { attempts.Add("*左视"); }
            else if (orientation == "*Right") { attempts.Add("*右视"); }
            else if (orientation == "*Back") { attempts.Add("*后视"); }
            else if (orientation == "*Bottom") { attempts.Add("*下视"); }
            else if (orientation == "*Isometric") { attempts.Add("*等轴测"); }
            string usedOrientation = orientation;
            foreach (string candidateOrientation in attempts)
            {
                try
                {
                    view = drawing.CreateDrawViewFromModelView3(b.SourcePath, candidateOrientation,
                        position[0] / MmPerM, position[1] / MmPerM, 0);
                }
                catch (Exception ex) { Log("view create failed for " + candidateOrientation + ": " + ex.Message); }
                if (view != null) { usedOrientation = candidateOrientation; break; }
            }
            if (view == null) throw new BridgeError("VIEW_FAILED", "SolidWorks 没有创建出视图 " + id + "（尝试：" + string.Join(",", attempts.ToArray()) + "）。");
            try { view.UseSheetScale = 1; } catch { }
            try { view.ScaleDecimal = 1.0; } catch { }
            if (!string.IsNullOrEmpty(label))
            {
                try { view.SetName2(label); } catch (Exception ex) { Log("view rename failed: " + ex.Message); }
            }
            DrawingViewState state = new DrawingViewState();
            state.Id = id;
            state.Label = label;
            state.Kind = "base";
            state.Orientation = usedOrientation;
            state.View = view;
            state.PositionMm = position;
            b.DrawingViews.Add(state);
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["id"] = id;
            result["kind"] = "base";
            result["orientation"] = usedOrientation;
            result["label"] = label;
            result["position"] = position;
            try { result["name"] = view.Name; } catch { }
            try
            {
                double[] actual = MathArray(view.Position);
                result["actualPositionMm"] = new object[] { Round(actual[0] * MmPerM, 3), Round(actual[1] * MmPerM, 3) };
            }
            catch { }
            return result;
        }

        public object AddDrawingSection(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以添加剖视图。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string parentId = Str(p, "parent", null);
            DrawingViewState parent = null;
            foreach (DrawingViewState item in b.DrawingViews)
                if (item.Id == parentId) { parent = item; break; }
            if (parent == null) throw new BridgeError("VIEW_NOT_FOUND", "找不到剖视图父视图 " + parentId + "。");
            string id = Str(p, "id", "section_" + b.DrawingViews.Count);
            string label = Str(p, "label", "A-A");
            double[] position = Point2(Field(p, "position"), "position");
            double[] line = Doubles(Field(p, "sectionLine"), "sectionLine");
            if (line.Length != 4) throw new BridgeError("BAD_REQUEST", "sectionLine 必须是四个数 [x1,y1,x2,y2]。");
            try
            {
                b.Doc.ClearSelection2(true);
                drawing.ActivateView(parent.View.Name);
                double parentX = parent.PositionMm[0];
                double parentY = parent.PositionMm[1];
                try
                {
                    double[] actualParent = MathArray(parent.View.Position);
                    parentX = actualParent[0] * MmPerM;
                    parentY = actualParent[1] * MmPerM;
                }
                catch { }
                double viewScale = 1.0;
                try { viewScale = parent.View.ScaleDecimal; } catch { }
                if (viewScale <= 0) viewScale = 1.0;
                b.Doc.SketchManager.InsertSketch(true);
                SketchSegment segment = b.Doc.SketchManager.CreateLine(
                    (line[0] - parentX) / viewScale / MmPerM, (line[1] - parentY) / viewScale / MmPerM, 0,
                    (line[2] - parentX) / viewScale / MmPerM, (line[3] - parentY) / viewScale / MmPerM, 0);
                b.Doc.SketchManager.InsertSketch(true);
                if (segment == null) throw new BridgeError("SECTION_FAILED", "没有生成剖切线。");
                b.Doc.ClearSelection2(true);
                bool selected = segment.Select4(false, null);
                if (!selected) throw new BridgeError("SECTION_FAILED", "没有选中剖切线。");
                View section = drawing.CreateSectionViewAt5(position[0] / MmPerM, position[1] / MmPerM, 0,
                    label, 0, null, 0);
                if (section == null) throw new BridgeError("SECTION_FAILED", "SolidWorks 没有生成剖视图。");
                try { section.UseSheetScale = 1; } catch { }
                try { section.ScaleDecimal = 1.0; } catch { }
                DrawingViewState state = new DrawingViewState();
                state.Id = id;
                state.Label = label;
                state.Kind = "section";
                state.Orientation = "section";
                state.View = section;
                state.PositionMm = position;
                b.DrawingViews.Add(state);
                return new Dictionary<string, object>
                {
                    { "id", id }, { "kind", "section" }, { "label", label }, { "position", position }
                };
            }
            catch (BridgeError) { throw; }
            catch (Exception ex) { throw new BridgeError("SECTION_FAILED", "创建剖视图 " + id + " 失败：" + ex.Message); }
        }

        private DrawingViewState RequireDrawingView(BuildState b, string id)
        {
            foreach (DrawingViewState view in b.DrawingViews)
                if (view.Id == id) return view;
            throw new BridgeError("VIEW_NOT_FOUND", "找不到工程图视图 " + id + "。");
        }

        public object InsertDrawingBom(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以插入 BOM。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            try
            {
                ISketchManager sketchManager = b.Doc.SketchManager as ISketchManager;
                if (sketchManager != null && sketchManager.ActiveSketch != null)
                    sketchManager.InsertSketch(true);
            }
            catch (Exception ex) { Log("closing active sketch before dimensions failed: " + ex.Message); }
            string viewId = Str(p, "view", null);
            DrawingViewState view = RequireDrawingView(b, viewId);
            string template = Str(p, "tableTemplate", null);
            if (string.IsNullOrEmpty(template) || !File.Exists(template))
                throw new BridgeError("NO_BOM_TEMPLATE", "找不到 BOM 模板：" + template);
            double[] position = Point2(Field(p, "position"), "position");
            try
            {
                b.Doc.ClearSelection2(true);
                drawing.ActivateView(view.View.Name);
                bool selected = false;
                try
                {
                    selected = b.Doc.Extension.SelectByID2(view.View.Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0);
                }
                catch (Exception ex) { Log("BOM view selection failed: " + ex.Message); }
                if (!selected)
                {
                    try { selected = view.View.SelectEntity(null, false); } catch { }
                }
                if (!selected) throw new BridgeError("BOM_FAILED", "没有选中工程图视图 " + viewId + "，无法插入 BOM。");
                BomTableAnnotation table = null;
                int[] bomTypes = new int[] { (int)swBomType_e.swBomType_PartsOnly, (int)swBomType_e.swBomType_TopLevelOnly };
                foreach (int bomType in bomTypes)
                {
                    try
                    {
                        table = view.View.InsertBomTable4(false, position[0] / MmPerM, position[1] / MmPerM,
                            (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft,
                            bomType, "", template, false, 0, false);
                    }
                    catch (Exception ex) { Log("InsertBomTable4 failed: " + ex.Message); }
                    if (table != null) break;
                }
                if (table == null)
                {
                    try
                    {
                        table = view.View.InsertBomTable3(false, position[0] / MmPerM, position[1] / MmPerM,
                            (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft,
                            (int)swBomType_e.swBomType_PartsOnly, "", template, false);
                    }
                    catch (Exception ex) { Log("InsertBomTable3 fallback failed: " + ex.Message); }
                }
                if (table == null) throw new BridgeError("BOM_FAILED", "SolidWorks 没有插入 BOM。");
                b.BomTable = table;
                b.BomView = view.View;
                int rowCount = 0, totalRowCount = 0;
                try
                {
                    IBomTable bomTable = view.View.GetBomTable() as IBomTable;
                    if (bomTable != null)
                    {
                        rowCount = bomTable.GetRowCount();
                        totalRowCount = bomTable.GetTotalRowCount();
                    }
                }
                catch (Exception ex) { Log("BOM row count failed: " + ex.Message); }
                if (rowCount == 0)
                {
                    try
                    {
                        for (int i = 0; i < 100; i++)
                        {
                            int count = table.GetComponentsCount(i);
                            if (count <= 0) break;
                            rowCount = i + 1;
                        }
                    }
                    catch (Exception ex) { Log("BOM row count fallback failed: " + ex.Message); }
                }
                List<string> properties = new List<string>();
                try
                {
                    for (int i = 0; i < 20; i++)
                    {
                        string prop = table.GetColumnCustomProperty(i);
                        if (string.IsNullOrEmpty(prop)) break;
                        properties.Add(prop);
                    }
                }
                catch (Exception ex) { Log("BOM column property inspect failed: " + ex.Message); }
                List<double> columnWidths = new List<double>();
                List<double> rowHeights = new List<double>();
                List<string> columnTitles = new List<string>();
                List<string[]> rowTexts = new List<string[]>();
                try
                {
                    ITableAnnotation tableAnnotation = table as ITableAnnotation;
                    if (tableAnnotation != null)
                    {
                        int columns = tableAnnotation.ColumnCount;
                        int rows = tableAnnotation.RowCount;
                        for (int i = 0; i < columns; i++)
                        {
                            columnWidths.Add(tableAnnotation.GetColumnWidth(i));
                            columnTitles.Add(tableAnnotation.GetColumnTitle(i));
                        }
                        for (int i = 0; i < rows; i++) rowHeights.Add(tableAnnotation.GetRowHeight(i));
                        for (int r = 0; r < rows; r++)
                        {
                            string[] cells = new string[columns];
                            for (int c = 0; c < columns; c++) cells[c] = tableAnnotation.get_Text(r, c);
                            rowTexts.Add(cells);
                        }
                    }
                }
                catch (Exception ex) { Log("BOM geometry inspect failed: " + ex.Message); }
                b.BomRows = rowCount;
                return new Dictionary<string, object>
                {
                    { "view", viewId },
                    { "rowCount", rowCount },
                    { "totalRowCount", totalRowCount },
                    { "columnProperties", properties.ToArray() },
                    { "columnWidths", columnWidths.ToArray() },
                    { "columnTitles", columnTitles.ToArray() },
                    { "rowHeights", rowHeights.ToArray() },
                    { "rowTexts", rowTexts.ToArray() },
                    { "position", position }
                };
            }
            catch (BridgeError) { throw; }
            catch (Exception ex) { throw new BridgeError("BOM_FAILED", "插入 BOM 失败：" + ex.Message); }
        }

        public object SetDrawingBomHeader(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以改 BOM 表头。");
            Activate(b);
            ITableAnnotation table = b.BomTable as ITableAnnotation;
            if (table == null) throw new BridgeError("BOM_FAILED", "没有 BOM 表。");
            int beforeStyle = 0, beforeCount = 0, beforeRows = 0, beforeTotalRows = 0;
            try { beforeStyle = table.GetHeaderStyle(); } catch { }
            try { beforeCount = table.GetHeaderCount(); } catch { }
            try { beforeRows = table.RowCount; } catch { }
            try { beforeTotalRows = table.TotalRowCount; } catch { }
            int targetCount = (int)Num(p, "headerCount", 2);
            bool ok = false;
            try { ok = table.SetHeader(beforeStyle, targetCount); } catch (Exception ex) { throw new BridgeError("BOM_HEADER_FAILED", "设置 BOM 表头失败：" + ex.Message); }
            int afterCount = 0, afterRows = 0, afterTotalRows = 0;
            try { afterCount = table.GetHeaderCount(); } catch { }
            try { afterRows = table.RowCount; } catch { }
            try { afterTotalRows = table.TotalRowCount; } catch { }
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "beforeStyle", beforeStyle },
                { "beforeHeaderCount", beforeCount },
                { "beforeRowCount", beforeRows },
                { "beforeTotalRowCount", beforeTotalRows },
                { "afterHeaderCount", afterCount },
                { "afterRowCount", afterRows },
                { "afterTotalRowCount", afterTotalRows }
            };
        }

        public object AddDrawingBalloons(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加零件序号。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string viewId = Str(p, "view", null);
            DrawingViewState view = RequireDrawingView(b, viewId);
            try
            {
                b.Doc.ClearSelection2(true);
                drawing.ActivateView(view.View.Name);
                bool viewSelected = false;
                try
                {
                    viewSelected = b.Doc.Extension.SelectByID2(view.View.Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0);
                }
                catch (Exception ex) { Log("balloon view selection failed: " + ex.Message); }
                if (!viewSelected)
                {
                    try { viewSelected = view.View.SelectEntity(null, false); } catch { }
                }
                if (!viewSelected) throw new BridgeError("BALLOON_FAILED", "没有选中工程图视图 " + viewId + "，无法自动标注零件序号。");
                try { b.Doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingBalloonsDisplayWithBentLeader, true); } catch { }
                try { b.Doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDetailingAnnotationUseBentLeaders, true); } catch { }
                AutoBalloonOptions options = drawing.CreateAutoBalloonOptions();
                if (options == null) throw new BridgeError("BALLOON_FAILED", "SolidWorks 没有创建自动气球选项。");
                options.Style = (int)swBalloonStyle_e.swBS_Underline;
                options.Size = (int)swBalloonFit_e.swBF_2Chars;
                options.Layout = (int)swBalloonLayoutType_e.swDetailingBalloonLayout_Square;
                options.ItemNumberStart = 1;
                options.ItemNumberIncrement = 1;
                options.ItemOrder = (int)swBalloonItemNumbersOrder_e.swBalloonItemNumbers_DoNotChangeItemNumbers;
                options.LeaderAttachmentToFaces = false;
                object created = drawing.AutoBalloon5(options);
                int count = 0;
                object[] items = created as object[];
                if (items != null) count = items.Length;
                else if (created != null) count = 1;
                object rawPositions = Field(p, "positions");
                if (rawPositions is Dictionary<string, object> && count > 0)
                {
                    Dictionary<string, object> positions = Dict(rawPositions, "positions");
                    try
                    {
                        if (items != null)
                        {
                            foreach (object raw in items)
                            {
                                INote note = raw as INote;
                                if (note == null)
                                {
                                    Annotation annotation = raw as Annotation;
                                    if (annotation != null) note = annotation.GetSpecificAnnotation() as INote;
                                }
                                if (note == null) continue;
                                string text = "";
                                try { text = note.GetText().Trim(); } catch { continue; }
                                if (!positions.ContainsKey(text)) continue;
                                double[] pos = Point2(positions[text], "balloon position");
                                try { note.SetTextPoint(pos[0] / MmPerM, pos[1] / MmPerM, 0); } catch { }
                            }
                        }
                        IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
                        int annotationCount = ext == null ? 0 : ext.GetAnnotationCount();
                        for (int i = 0; i < annotationCount && i < 400; i++)
                        {
                            Annotation annotation = ext.IGetAnnotations(i) as Annotation;
                            if (annotation == null) continue;
                            INote note = annotation.GetSpecificAnnotation() as INote;
                            if (note == null) continue;
                            string text = "";
                            try { text = note.GetText().Trim(); } catch { continue; }
                            if (!positions.ContainsKey(text)) continue;
                            double[] pos = Point2(positions[text], "balloon position");
                            try { note.SetTextPoint(pos[0] / MmPerM, pos[1] / MmPerM, 0); } catch { }
                        }
                    }
                    catch (Exception ex) { Log("balloon reposition failed: " + ex.Message); }
                }
                b.BalloonCount += count;
                return new Dictionary<string, object>
                {
                    { "view", viewId },
                    { "count", count }
                };
            }
            catch (BridgeError) { throw; }
            catch (Exception ex) { throw new BridgeError("BALLOON_FAILED", "自动零件序号失败：" + ex.Message); }
        }

        public object InspectDrawingAux(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            List<object> tables = new List<object>();
            foreach (DrawingViewState view in b.DrawingViews)
            {
                object[] annotations = null;
                try { annotations = view.View.GetTableAnnotations() as object[]; } catch { }
                if (annotations == null) continue;
                foreach (object raw in annotations)
                {
                    ITableAnnotation table = raw as ITableAnnotation;
                    if (table == null) continue;
                    Dictionary<string, object> info = new Dictionary<string, object>();
                    info["view"] = view.Id;
                    info["rowCount"] = table.RowCount;
                    info["columnCount"] = table.ColumnCount;
                    List<string> titles = new List<string>();
                    List<double> widths = new List<double>();
                    for (int i = 0; i < table.ColumnCount; i++)
                    {
                        try { titles.Add(table.GetColumnTitle(i)); } catch { titles.Add(""); }
                        try { widths.Add(Round(table.GetColumnWidth(i) * MmPerM, 3)); } catch { widths.Add(0); }
                    }
                    info["columnTitles"] = titles.ToArray();
                    info["columnWidthsMm"] = widths.ToArray();
                    tables.Add(info);
                }
            }
            List<object> notes = new List<object>();
            try
            {
                ISheet sheet = drawing.GetCurrentSheet() as ISheet;
                if (sheet != null)
                {
                    ITitleBlock titleBlock = sheet.TitleBlock as ITitleBlock;
                    if (titleBlock != null)
                    {
                        object[] titleNotes = titleBlock.GetNotes() as object[];
                        if (titleNotes != null)
                        {
                            foreach (object raw in titleNotes)
                            {
                                INote note = raw as INote;
                                if (note == null) continue;
                                notes.Add(note.GetText());
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { notes.Add("ERROR: " + ex.Message); }
            if (b.BomTable != null)
            {
                try
                {
                    ITableAnnotation bomAsTable = b.BomTable as ITableAnnotation;
                    if (bomAsTable != null)
                    {
                        Dictionary<string, object> bomInfo = new Dictionary<string, object>();
                        bomInfo["rowCount"] = bomAsTable.RowCount;
                        bomInfo["columnCount"] = bomAsTable.ColumnCount;
                        List<string> titles = new List<string>();
                        List<double> widths = new List<double>();
                        for (int i = 0; i < bomAsTable.ColumnCount; i++)
                        {
                            try { titles.Add(bomAsTable.GetColumnTitle(i)); } catch { titles.Add(""); }
                            try { widths.Add(Round(bomAsTable.GetColumnWidth(i) * MmPerM, 3)); } catch { widths.Add(0); }
                        }
                        bomInfo["columnTitles"] = titles.ToArray();
                        bomInfo["columnWidthsMm"] = widths.ToArray();
                        tables.Add(bomInfo);
                    }
                }
                catch (Exception ex) { tables.Add("BOM table error: " + ex.Message); }
            }
            List<object> blocks = new List<object>();
            try
            {
                object[] definitions = drawing.GetBlockDefinitions() as object[];
                if (definitions != null)
                {
                    foreach (object raw in definitions)
                    {
                        IBlockDefinition definition = raw as IBlockDefinition;
                        if (definition == null) continue;
                        Dictionary<string, object> info = new Dictionary<string, object>();
                        info["name"] = definition.Name;
                        List<string> blockNotes = new List<string>();
                        object[] notesArray = definition.GetNotes() as object[];
                        if (notesArray != null)
                        {
                            foreach (object n in notesArray)
                            {
                                INote note = n as INote;
                                if (note != null) blockNotes.Add(note.GetText());
                            }
                        }
                        info["notes"] = blockNotes.ToArray();
                        blocks.Add(info);
                    }
                }
            }
            catch (Exception ex) { blocks.Add("block inspect error: " + ex.Message); }
            List<object> annotationList = new List<object>();
            try
            {
                IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
                int count = ext == null ? 0 : ext.GetAnnotationCount();
                for (int i = 0; i < count && i < 200; i++)
                {
                    Annotation annotation = ext.IGetAnnotations(i) as Annotation;
                    if (annotation == null) continue;
                    Dictionary<string, object> info = new Dictionary<string, object>();
                    info["index"] = i;
                    info["type"] = annotation.GetType();
                    try { info["name"] = annotation.GetName(); } catch { }
                    object specific = annotation.GetSpecificAnnotation();
                    INote note = specific as INote;
                    if (note != null) info["text"] = note.GetText();
                    annotationList.Add(info);
                }
            }
            catch (Exception ex) { annotationList.Add("annotation inspect error: " + ex.Message); }
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = buildId;
            result["tables"] = tables.ToArray();
            result["titleBlockNotes"] = notes.ToArray();
            result["blocks"] = blocks.ToArray();
            result["annotations"] = annotationList.ToArray();
            result["metrics"] = DrawingMetrics(b);
            return result;
        }

        private void CollectFeatureTree(IFeature feature, int depth, List<object> result)
        {
            if (feature == null || depth > 12) return;
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["depth"] = depth;
            item["name"] = feature.Name;
            item["type"] = feature.GetTypeName2();
            result.Add(item);
            IFeature child = feature.GetFirstSubFeature() as IFeature;
            while (child != null)
            {
                CollectFeatureTree(child, depth + 1, result);
                child = child.GetNextSubFeature() as IFeature;
            }
        }

        private void CollectSketchTexts(IFeature feature, int depth, List<object> result)
        {
            if (feature == null || depth > 12) return;
            if (feature.GetTypeName2() == "ProfileFeature")
            {
                try
                {
                    ISketch sketch = feature.GetSpecificFeature2() as ISketch;
                    if (sketch != null)
                    {
                        object[] textSegments = sketch.GetSketchTextSegments() as object[];
                        if (textSegments != null)
                        {
                            foreach (object raw in textSegments)
                            {
                                ISketchText sketchText = raw as ISketchText;
                                if (sketchText == null) continue;
                                Dictionary<string, object> info = new Dictionary<string, object>();
                                info["feature"] = feature.Name;
                                info["text"] = sketchText.Text;
                                result.Add(info);
                            }
                        }
                    }
                }
                catch (Exception ex) { result.Add("sketch text error " + feature.Name + ": " + ex.Message); }
            }
            IFeature child = feature.GetFirstSubFeature() as IFeature;
            while (child != null)
            {
                CollectSketchTexts(child, depth + 1, result);
                child = child.GetNextSubFeature() as IFeature;
            }
        }

        public object InspectTitleBlockLines(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            List<object> lines = new List<object>();
            drawing.EditTemplate();
            try
            {
                IFeature sheet = b.Doc.FirstFeature() as IFeature;
                while (sheet != null)
                {
                    if (sheet.GetTypeName2() == "DrSheet")
                    {
                        IFeature template = sheet.GetFirstSubFeature() as IFeature;
                        while (template != null)
                        {
                            if (template.GetTypeName2() == "DrTemplate")
                            {
                                IFeature sketchFeature = template.GetFirstSubFeature() as IFeature;
                                while (sketchFeature != null)
                                {
                                    if (sketchFeature.GetTypeName2() == "ProfileFeature")
                                    {
                                        try
                                        {
                                            ISketch sketch = sketchFeature.GetSpecificFeature2() as ISketch;
                                            object[] segments = sketch == null ? null : sketch.GetSketchSegments() as object[];
                                            if (segments != null)
                                            {
                                                foreach (object raw in segments)
                                                {
                                                    ISketchLine line = raw as ISketchLine;
                                                    if (line == null) continue;
                                                    SketchPoint a = line.GetStartPoint2() as SketchPoint;
                                                    SketchPoint c = line.GetEndPoint2() as SketchPoint;
                                                    if (a == null || c == null) continue;
                                                    double x1 = a.X / MmPerM, y1 = a.Y / MmPerM;
                                                    double x2 = c.X / MmPerM, y2 = c.Y / MmPerM;
                                                    if (Math.Max(x1, x2) < 250 || Math.Max(y1, y2) > 80) continue;
                                                    lines.Add(new Dictionary<string, object>
                                                    {
                                                        { "x1", Round(x1, 3) }, { "y1", Round(y1, 3) },
                                                        { "x2", Round(x2, 3) }, { "y2", Round(y2, 3) },
                                                        { "construction", ((ISketchSegment)line).ConstructionGeometry }
                                                    });
                                                }
                                            }
                                        }
                                        catch { }
                                    }
                                    sketchFeature = sketchFeature.GetNextSubFeature() as IFeature;
                                }
                            }
                            template = template.GetNextSubFeature() as IFeature;
                        }
                    }
                    sheet = sheet.GetNextFeature() as IFeature;
                }
                try
                {
                    object[] definitions = drawing.GetBlockDefinitions() as object[];
                    if (definitions != null)
                    {
                        foreach (object raw in definitions)
                        {
                            IBlockDefinition definition = raw as IBlockDefinition;
                            if (definition == null) continue;
                            CollectTitleBlockSketchLines(definition.GetSketch(), lines);
                        }
                    }
                }
                catch { }
                try
                {
                    ISheet currentSheet = drawing.GetCurrentSheet() as ISheet;
                    ISketch templateSketch = currentSheet == null ? null : currentSheet.GetTemplateSketch() as ISketch;
                    CollectTitleBlockSketchLines(templateSketch, lines);
                }
                catch { }
            }
            finally
            {
                try { drawing.EditSheet(); } catch { }
            }
            return new Dictionary<string, object> { { "lines", lines.ToArray() }, { "count", lines.Count } };
        }

        private void CollectTitleBlockSketchLines(ISketch sketch, List<object> lines)
        {
            if (sketch == null) return;
            object[] segments = sketch.GetSketchSegments() as object[];
            if (segments == null) return;
            foreach (object raw in segments)
            {
                ISketchLine line = raw as ISketchLine;
                if (line == null) continue;
                SketchPoint a = line.GetStartPoint2() as SketchPoint;
                SketchPoint c = line.GetEndPoint2() as SketchPoint;
                if (a == null || c == null) continue;
                double x1 = a.X / MmPerM, y1 = a.Y / MmPerM;
                double x2 = c.X / MmPerM, y2 = c.Y / MmPerM;
                if (Math.Max(x1, x2) < 250 || Math.Max(y1, y2) > 80) continue;
                lines.Add(new Dictionary<string, object>
                {
                    { "x1", Round(x1, 3) }, { "y1", Round(y1, 3) },
                    { "x2", Round(x2, 3) }, { "y2", Round(y2, 3) }
                });
            }
        }

        public object InspectSheetFormat(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            List<object> features = new List<object>();
            List<object> deepFeatures = new List<object>();
            List<object> editBlocks = new List<object>();
            List<object> editAnnotations = new List<object>();
            List<object> sketchTexts = new List<object>();
            drawing.EditTemplate();
            try
            {
                IFeature first = b.Doc.FirstFeature() as IFeature;
                int guard = 0;
                while (first != null && guard < 500)
                {
                    Dictionary<string, object> item = new Dictionary<string, object>();
                    item["name"] = first.Name;
                    item["type"] = first.GetTypeName2();
                    if (first.GetTypeName2() == "Note")
                    {
                        try
                        {
                            INote note = first.GetSpecificFeature2() as INote;
                            if (note != null) item["text"] = note.GetText();
                        }
                        catch (Exception ex) { item["textError"] = ex.Message; }
                    }
                    features.Add(item);
                    first = first.GetNextFeature() as IFeature;
                    guard++;
                }
                IFeature sheetFeature = b.Doc.FirstFeature() as IFeature;
                while (sheetFeature != null)
                {
                    if (sheetFeature.GetTypeName2() == "DrSheet")
                    {
                        CollectFeatureTree(sheetFeature, 0, deepFeatures);
                        CollectSketchTexts(sheetFeature, 0, sketchTexts);
                        IFeature templateFeature = sheetFeature.GetFirstSubFeature() as IFeature;
                        while (templateFeature != null)
                        {
                            if (templateFeature.GetTypeName2() == "DrTemplate")
                            {
                                IFeature sketchFeature = templateFeature.GetFirstSubFeature() as IFeature;
                                while (sketchFeature != null)
                                {
                                    if (sketchFeature.GetTypeName2() == "ProfileFeature")
                                    {
                                        try
                                        {
                                            object specific = sketchFeature.GetSpecificFeature2();
                                            ISketch sketch = specific as ISketch;
                                            if (sketch != null)
                                            {
                                                object[] textSegments = sketch.GetSketchTextSegments() as object[];
                                                if (textSegments != null)
                                                {
                                                    foreach (object raw in textSegments)
                                                    {
                                                        ISketchText sketchText = raw as ISketchText;
                                                        if (sketchText == null) continue;
                                                        Dictionary<string, object> info = new Dictionary<string, object>();
                                                        info["type"] = "SketchText";
                                                        info["text"] = sketchText.Text;
                                                        editAnnotations.Add(info);
                                                    }
                                                }
                                            }
                                        }
                                        catch (Exception ex) { editAnnotations.Add("template sketch inspect error: " + ex.Message); }
                                    }
                                    sketchFeature = sketchFeature.GetNextSubFeature() as IFeature;
                                }
                            }
                            templateFeature = templateFeature.GetNextSubFeature() as IFeature;
                        }
                        break;
                    }
                    sheetFeature = sheetFeature.GetNextFeature() as IFeature;
                }
                try
                {
                    object[] definitions = drawing.GetBlockDefinitions() as object[];
                    if (definitions != null)
                    {
                        foreach (object raw in definitions)
                        {
                            IBlockDefinition definition = raw as IBlockDefinition;
                            if (definition == null) continue;
                            Dictionary<string, object> info = new Dictionary<string, object>();
                            info["name"] = definition.Name;
                            List<string> blockNotes = new List<string>();
                            object[] notesArray = definition.GetNotes() as object[];
                            if (notesArray != null)
                            {
                                foreach (object n in notesArray)
                                {
                                    INote note = n as INote;
                                    if (note != null) blockNotes.Add(note.GetText());
                                }
                            }
                            info["notes"] = blockNotes.ToArray();
                            editBlocks.Add(info);
                        }
                    }
                }
                catch (Exception ex) { editBlocks.Add("block inspect error: " + ex.Message); }
                try
                {
                    IModelDocExtension ext = b.Doc.Extension as IModelDocExtension;
                    int count = ext == null ? 0 : ext.GetAnnotationCount();
                    for (int i = 0; i < count && i < 300; i++)
                    {
                        Annotation annotation = ext.IGetAnnotations(i) as Annotation;
                        if (annotation == null) continue;
                        Dictionary<string, object> info = new Dictionary<string, object>();
                        info["index"] = i;
                        info["type"] = annotation.GetType();
                        try { info["name"] = annotation.GetName(); } catch { }
                        object specific = annotation.GetSpecificAnnotation();
                        INote note = specific as INote;
                        if (note != null) info["text"] = note.GetText();
                        editAnnotations.Add(info);
                    }
                }
                catch (Exception ex) { editAnnotations.Add("annotation inspect error: " + ex.Message); }
                try
                {
                    ISheet editSheet = drawing.GetCurrentSheet() as ISheet;
                    ITitleBlock titleBlock = editSheet == null ? null : editSheet.TitleBlock as ITitleBlock;
                    if (titleBlock != null)
                    {
                        object[] titleNotes = titleBlock.GetNotes() as object[];
                        if (titleNotes != null)
                        {
                            foreach (object rawNote in titleNotes)
                            {
                                INote note = rawNote as INote;
                                if (note == null) continue;
                                Dictionary<string, object> info = new Dictionary<string, object>();
                                info["type"] = "TitleBlockNote";
                                info["text"] = note.GetText();
                                editAnnotations.Add(info);
                            }
                        }
                    }
                }
                catch (Exception ex) { editAnnotations.Add("title block inspect error: " + ex.Message); }
                List<object> selection = new List<object>();
                try
                {
                    b.Doc.ClearSelection2(true);
                    b.Doc.Extension.SelectAll();
                    ISelectionMgr selectionMgr = b.Doc.SelectionManager as ISelectionMgr;
                    int selectedCount = selectionMgr == null ? 0 : selectionMgr.GetSelectedObjectCount2(0);
                    for (int i = 0; i < selectedCount && i < 200; i++)
                    {
                        object selected = selectionMgr.GetSelectedObject6(i, 0);
                        if (selected == null) continue;
                        Dictionary<string, object> info = new Dictionary<string, object>();
                        info["index"] = i;
                        info["objectType"] = selected.GetType().Name;
                        INote note = selected as INote;
                        if (note != null)
                        {
                            info["text"] = note.GetText();
                            try
                            {
                                object tp = note.GetTextPoint2();
                                info["textPointRawType"] = tp == null ? "null" : tp.GetType().FullName;
                                double[] data = null;
                                try { data = MathArray(tp); } catch { }
                                if (data == null)
                                {
                                    IMathPoint mathPoint = tp as IMathPoint;
                                    if (mathPoint != null) data = MathArray(mathPoint.ArrayData);
                                }
                                if (data != null && data.Length >= 2)
                                    info["textPointMm"] = new object[] { Round(data[0] * MmPerM, 2), Round(data[1] * MmPerM, 2) };
                            }
                            catch (Exception ex) { info["textPointError"] = ex.Message; }
                            try { info["linked"] = note.PropertyLinkedText; } catch { }
                            try { info["readOnly"] = note.ReadOnly; } catch { }
                        }
                        ITableAnnotation table = selected as ITableAnnotation;
                        if (table != null)
                        {
                            info["rows"] = table.RowCount;
                            info["columns"] = table.ColumnCount;
                            info["title"] = table.Title;
                        }
                        selection.Add(info);
                    }
                    b.Doc.ClearSelection2(true);
                }
                catch (Exception ex) { selection.Add("selection inspect error: " + ex.Message); }
                editAnnotations.Add(new Dictionary<string, object> { { "selection", selection.ToArray() } });
                try
                {
                    ISheet currentSheet = drawing.GetCurrentSheet() as ISheet;
                    ISketch templateSketch = currentSheet == null ? null : currentSheet.GetTemplateSketch() as ISketch;
                    if (templateSketch != null)
                    {
                        object[] textSegments = templateSketch.GetSketchTextSegments() as object[];
                        if (textSegments != null)
                        {
                            foreach (object raw in textSegments)
                            {
                                ISketchText sketchText = raw as ISketchText;
                                if (sketchText == null) continue;
                                Dictionary<string, object> info = new Dictionary<string, object>();
                                info["type"] = "SketchText";
                                info["text"] = sketchText.Text;
                                editAnnotations.Add(info);
                            }
                        }
                    }
                }
                catch (Exception ex) { editAnnotations.Add("sketch text inspect error: " + ex.Message); }
            }
            finally
            {
                try { drawing.EditSheet(); } catch { }
            }
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["features"] = features.ToArray();
            result["subfeatures"] = deepFeatures.ToArray();
            result["blocks"] = editBlocks.ToArray();
            result["annotations"] = editAnnotations.ToArray();
            result["sketchTexts"] = sketchTexts.ToArray();
            result["tables"] = null;
            return result;
        }

        public object EditDrawingTitleBlock(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string name = Str(p, "name", "壁装阅读灯转轴座");
            string drawingNumber = Str(p, "drawingNumber", "J-00");
            double mass = Num(p, "mass", 0.0);
            string massText = Str(p, "massText", mass > 0 ? mass.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "");
            string scale = Str(p, "scale", "1:1");
            string unitName = Str(p, "unitName", "（单位名称）");
            string sheetCount = Str(p, "sheetCount", "1");
            List<object> changed = new List<object>();
            double[] weightPos = null;
            double[] scalePos = null;
            double[] codePos = null;
            double[] namePos = null;
            bool nameSet = false;
            bool codeSet = false;
            INote nameNote = null;
            INote codeNote = null;
            INote weightNote = null;
            INote scaleNote = null;
            INote sheetCountNote = null;
            INote stageNote = null;
            double[] stagePos = null;
            drawing.EditTemplate();
            try
            {
                b.Doc.ClearSelection2(true);
                b.Doc.Extension.SelectAll();
                ISelectionMgr selectionMgr = b.Doc.SelectionManager as ISelectionMgr;
                int count = selectionMgr == null ? 0 : selectionMgr.GetSelectedObjectCount2(0);
                for (int i = 0; i < count; i++)
                {
                    INote note = selectionMgr.GetSelectedObject6(i, 0) as INote;
                    if (note == null) continue;
                    string text = "";
                    try { text = note.GetText(); } catch { }
                    double[] point = note.GetTextPoint2() as double[];
                    if (text.Contains("（图样名称）"))
                    {
                        namePos = point;
                        nameNote = note;
                        try { nameSet = note.SetText(name); } catch { }
                        if (!nameSet) { try { note.Visible = false; } catch { } }
                        changed.Add("name");
                    }
                    else if (text.StartsWith("（图样代号）"))
                    {
                        codePos = point;
                        codeNote = note;
                        try
                        {
                            note.PropertyLinkedText = drawingNumber;
                            codeSet = true;
                        }
                        catch (Exception ex) { Log("drawing number unlink failed: " + ex.Message); }
                        if (!codeSet)
                        {
                            try { codeSet = note.SetText(drawingNumber); } catch { }
                        }
                        if (!codeSet)
                        {
                            try { note.Visible = false; } catch { }
                        }
                        changed.Add("drawingNumber");
                    }
                    else if (text.Contains("共") && text.Contains("张") && text.Contains("第"))
                    {
                        try { note.SetText("共 " + sheetCount + " 张 第 1 张"); } catch { }
                        sheetCountNote = note;
                        changed.Add("sheetCount");
                    }
                    else if (text.Trim() == "段落标记")
                    {
                        try { note.SetText("阶段标记"); } catch { }
                        stageNote = note;
                        stagePos = point;
                        changed.Add("stageLabel");
                    }
                    else if (text.Trim() == "重量" || text.Trim() == "质量")
                    {
                        weightPos = point;
                        weightNote = note;
                        try { note.SetText("质量"); } catch { }
                    }
                    else if (text.Trim() == "比例") { scalePos = point; scaleNote = note; }
                    else if (text.Contains("（单位名称）")) { unitName = text; }
                }
                b.Doc.ClearSelection2(true);
            }
            finally
            {
                try { drawing.EditSheet(); } catch { }
            }
            if (!nameSet && namePos != null)
            {
                nameNote = AddDrawingText(drawing, name, namePos, 5.0);
            }
            if (codePos != null && !codeSet)
            {
                codeNote = AddDrawingText(drawing, drawingNumber, codePos, 5.0);
            }
            if (namePos != null)
            {
                INote unitNote = AddDrawingText(drawing, unitName, new double[] { 381.2 / MmPerM, 51.9 / MmPerM }, 3.5);
                CenterNote(unitNote, 381.2, 51.9);
            }
            CenterNote(nameNote, 381.2, 32.7);
            CenterNote(codeNote, 381.2, 17.0);
            if (weightNote != null) { CenterNote(weightNote, 343.92, 30.82); SetNoteHeight(weightNote, 3.5); }
            if (scaleNote != null) { CenterNote(scaleNote, 356.24, 30.82); SetNoteHeight(scaleNote, 3.5); }
            if (sheetCountNote != null) { CenterNote(sheetCountNote, 323.25, 12.71); SetNoteHeight(sheetCountNote, 2.5); }
            if (stageNote != null && stagePos != null) { CenterNote(stageNote, stagePos[0] * MmPerM, stagePos[1] * MmPerM); SetNoteHeight(stageNote, 2.5); }
            if (weightPos != null && !string.IsNullOrEmpty(massText))
            {
                INote massNote = AddDrawingText(drawing, massText, new double[] { weightPos[0], weightPos[1] - 10.5 / MmPerM }, 3.5);
                CenterNote(massNote, 343.92, 20.32);
            }
            if (scalePos != null)
            {
                INote scaleValueNote = AddDrawingText(drawing, scale, new double[] { scalePos[0], scalePos[1] - 10.5 / MmPerM }, 3.5);
                CenterNote(scaleValueNote, 356.24, 20.32);
            }
            try { b.Doc.ForceRebuild3(false); } catch { }
            return new Dictionary<string, object>
            {
                { "changed", changed.ToArray() },
                { "name", name },
                { "drawingNumber", drawingNumber },
                { "mass", massText },
                { "scale", scale }
            };
        }

        private INote AddSheetNote(BuildState b, string text, double[] pointMeters)
        {
            if (string.IsNullOrEmpty(text) || pointMeters == null) return null;
            INote note = null;
            try { note = b.Doc.InsertNote(text) as INote; } catch { return null; }
            if (note == null) return null;
            try { note.SetTextPoint(pointMeters[0], pointMeters[1], 0); } catch { }
            return note;
        }

        private INote AddDrawingText(IDrawingDoc drawing, string text, double[] pointMeters, double heightMm)
        {
            if (drawing == null || string.IsNullOrEmpty(text) || pointMeters == null) return null;
            try
            {
                return drawing.CreateText2(text, pointMeters[0], pointMeters[1], 0, heightMm / MmPerM, 0) as INote;
            }
            catch { return null; }
        }

        private void CenterNote(INote note, double xMm, double yMm)
        {
            if (note == null) return;
            try { note.SetTextJustification((int)swTextJustification_e.swTextJustificationCenter); } catch { }
            try { note.SetTextVerticalJustification((int)swVerticalJustification_e.swVerticalJustificationMiddle); } catch { }
            try { note.SetTextPoint(xMm / MmPerM, yMm / MmPerM, 0); } catch { }
        }

        private void SetNoteHeight(INote note, double heightMm)
        {
            if (note == null) return;
            try
            {
                TextFormat format = note.GetTextFormat() as TextFormat;
                if (format == null) return;
                format.CharHeight = heightMm / MmPerM;
                note.SetTextFormat(0, format);
            }
            catch { }
        }

        public object SetDrawingBomData(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以编辑 BOM。");
            Activate(b);
            ITableAnnotation table = b.BomTable as ITableAnnotation;
            if (table == null) throw new BridgeError("NO_BOM", "还没有可编辑的 BOM 表。");
            object[] rows = Field(p, "rows") == null ? new object[0] : AsArray(Field(p, "rows"), "rows");
            List<object> results = new List<object>();
            for (int i = 0; i < rows.Length; i++)
            {
                Dictionary<string, object> row = Dict(rows[i], "rows[" + i + "]");
                Dictionary<string, object> status = new Dictionary<string, object>();
                status["row"] = i;
                foreach (string[] definition in new string[][]
                {
                    new string[] { "code", "1" },
                    new string[] { "name", "2" },
                    new string[] { "material", "4" },
                    new string[] { "unitMass", "5" },
                    new string[] { "totalMass", "6" },
                    new string[] { "remark", "7" }
                })
                {
                    if (Field(row, definition[0]) == null) continue;
                    int column = int.Parse(definition[1]);
                    string value = Convert.ToString(Field(row, definition[0]));
                    try
                    {
                        table.set_Text(i, column, value);
                        status[definition[0]] = value;
                    }
                    catch (Exception ex) { status[definition[0]] = "ERROR: " + ex.Message; }
                }
                results.Add(status);
            }
            return new Dictionary<string, object>
            {
                { "rows", results.ToArray() },
                { "tableRowCount", table.RowCount }
            };
        }

        public object InsertDrawingDimensions(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以插入模型尺寸。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string viewId = Str(p, "view", null);
            DrawingViewState view = RequireDrawingView(b, viewId);
            b.Doc.ClearSelection2(true);
            drawing.ActivateView(view.View.Name);
            bool selected = false;
            try { selected = b.Doc.Extension.SelectByID2(view.View.Name, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0); } catch { }
            int before = 0;
            try { before = view.View.GetDisplayDimensionCount(); } catch { }
            object inserted = null;
            bool fallbackUsed = false;
            try { inserted = drawing.InsertModelAnnotations3(0, 32768, false, false, false, false); } catch (Exception ex) { Log("InsertModelAnnotations3 failed: " + ex.Message); }
            int afterMarked = before;
            try { afterMarked = view.View.GetDisplayDimensionCount(); } catch { }
            if (afterMarked <= before)
            {
                try { drawing.InsertModelDimensions(0); fallbackUsed = true; } catch (Exception ex) { Log("InsertModelDimensions failed: " + ex.Message); }
            }
            int after = before;
            try { after = view.View.GetDisplayDimensionCount(); } catch { }
            int insertedCount = Math.Max(0, after - before);
            b.DimensionCount += insertedCount;
            return new Dictionary<string, object>
            {
                { "view", viewId },
                { "selected", selected },
                { "before", before },
                { "after", after },
                { "inserted", insertedCount },
                { "markedResult", inserted == null ? null : "returned" },
                { "fallbackUsed", fallbackUsed }
            };
        }

        private double[] Point3Meters(object value, string what)
        {
            double[] p = Doubles(value, what);
            if (p.Length < 2) throw new BridgeError("BAD_REQUEST", what + " 至少需要两个数");
            return new double[] { p[0] / MmPerM, p[1] / MmPerM, p.Length > 2 ? p[2] / MmPerM : 0 };
        }

        public object AddDrawingDimensions(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加尺寸。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            string viewId = Str(p, "view", null);
            if (!string.IsNullOrEmpty(viewId))
            {
                DrawingViewState activeView = RequireDrawingView(b, viewId);
                drawing.ActivateView(activeView.View.Name);
            }
            try
            {
                ISheet currentSheetForDimensions = drawing.GetCurrentSheet() as ISheet;
                if (currentSheetForDimensions != null) drawing.ActivateSheet(currentSheetForDimensions.GetName());
            }
            catch (Exception ex) { Log("activating sheet before dimensions failed: " + ex.Message); }
            object[] items = Field(p, "items") == null ? new object[0] : AsArray(Field(p, "items"), "items");
            List<object> results = new List<object>();
            foreach (object rawItem in items)
            {
                Dictionary<string, object> item = Dict(rawItem, "dimension");
                string kind = Str(item, "kind", "linear");
                double textHeight = Num(item, "textHeight", 3.5) / MmPerM;
                double rawValue = Num(item, "value", 0);
                double value = rawValue / MmPerM;
                string overrideText = Str(item, "text", null);
                DisplayDimension dim = null;
                try
                {
                    if (kind == "diameter")
                    {
                        double[] center = Point3Meters(Field(item, "center"), "center");
                        double radius = Num(item, "radius", 0) / MmPerM;
                        double[] near = new double[] { center[0] + radius, center[1], 0 };
                        double[] far = new double[] { center[0] - radius, center[1], 0 };
                        double[] normal = new double[] { 0, 0, 1 };
                        double[] textPoint = Point3Meters(Field(item, "textPoint"), "textPoint");
                        dim = drawing.CreateDiamDim4(textPoint, near, far, normal, textPoint, value, textHeight) as DisplayDimension;
                    }
                    else
                    {
                        double[] p0 = Point3Meters(Field(item, "p0"), "p0");
                        double[] p1 = Point3Meters(Field(item, "p1"), "p1");
                        double[] p3 = Point3Meters(Field(item, "p3"), "p3");
                        double[] p4 = Point3Meters(Field(item, "p4"), "p4");
                        double[] normal = new double[] { 0, 0, 1 };
                        double[] textPoint = Point3Meters(Field(item, "textPoint"), "textPoint");
                        double angle = Num(item, "angle", 0) * Math.PI / 180.0;
                        dim = drawing.CreateLinearDim3(p0, p1, normal, p3, p4, value, 0, "",
                            textPoint, angle, textHeight, "", "", "", "", 0, "", "", 0,
                            0.0035, (int)swArrowStyle_e.swCLOSED_ARROWHEAD, 2, 0, 0.002, false, 0) as DisplayDimension;
                    }
                    if (dim == null) throw new BridgeError("DIMENSION_FAILED", "SolidWorks 没有创建出尺寸。");
                    if (kind != "diameter")
                    {
                        string linearText = !string.IsNullOrEmpty(overrideText)
                            ? overrideText
                            : rawValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                        dim.SetText(0, linearText);
                    }
                    else if (!string.IsNullOrEmpty(overrideText))
                    {
                        dim.SetText(0, overrideText);
                    }
                    string displayText = "";
                    try { displayText = dim.GetText(0); } catch { }
                    b.DimensionCount++;
                    results.Add(new Dictionary<string, object> { { "kind", kind }, { "text", overrideText ?? "" }, { "displayText", displayText }, { "ok", true } });
                }
                catch (Exception ex)
                {
                    results.Add(new Dictionary<string, object> { { "kind", kind }, { "ok", false }, { "error", ex.Message } });
                }
            }
            return new Dictionary<string, object> { { "results", results.ToArray() }, { "dimensionCount", b.DimensionCount } };
        }

        public object AddDrawingNotes(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加注释。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            object[] items = Field(p, "items") == null ? new object[0] : AsArray(Field(p, "items"), "items");
            List<object> results = new List<object>();
            foreach (object rawItem in items)
            {
                Dictionary<string, object> item = Dict(rawItem, "note");
                string text = Str(item, "text", "");
                double[] point = Point3Meters(Field(item, "point"), "point");
                double height = Num(item, "height", 3.5) / MmPerM;
                try
                {
                    INote note = drawing.CreateText2(text, point[0], point[1], 0, height, 0) as INote;
                    string font = Str(item, "font", null);
                    if (note != null && !string.IsNullOrEmpty(font))
                    {
                        try
                        {
                            TextFormat format = note.GetTextFormat() as TextFormat;
                            if (format != null)
                            {
                                format.TypeFaceName = font;
                                format.CharHeight = height;
                                note.SetTextFormat(0, format);
                                try { note.SetTextFormatAtIndex(0, format); } catch { }
                            }
                        }
                        catch (Exception ex) { Log("note font override failed: " + ex.Message); }
                    }
                    b.NoteCount++;
                    results.Add(new Dictionary<string, object> { { "text", text }, { "ok", note != null } });
                }
                catch (Exception ex)
                {
                    results.Add(new Dictionary<string, object> { { "text", text }, { "ok", false }, { "error", ex.Message } });
                }
            }
            return new Dictionary<string, object> { { "results", results.ToArray() }, { "noteCount", b.NoteCount } };
        }

        public object SetPartMaterial(Dictionary<string, object> p)
        {
            string partPath = Str(p, "partPath", null);
            string material = Str(p, "material", "1060 合金");
            string database = Str(p, "database", "solidworks materials.sldmat");
            if (string.IsNullOrEmpty(partPath) || !File.Exists(partPath))
                throw new BridgeError("PART_NOT_FOUND", "找不到零件：" + partPath);
            Connect(Str(p, "solidworksExecutable", null), true);
            IModelDoc2 doc = app.GetOpenDocumentByName(partPath) as IModelDoc2;
            bool opened = false;
            if (doc == null)
            {
                int errors = 0, warnings = 0;
                doc = app.OpenDoc6(partPath, (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as IModelDoc2;
                opened = true;
            }
            if (doc == null) throw new BridgeError("OPEN_PART_FAILED", "打不开零件：" + partPath);
            IPartDoc part = doc as IPartDoc;
            if (part == null) throw new BridgeError("OPEN_PART_FAILED", "不是零件文档：" + partPath);
            try
            {
                part.SetMaterialPropertyName2("", database, material);
                string db = "";
                string actual = part.GetMaterialPropertyName2("", out db);
                doc.SaveAs(partPath);
                return new Dictionary<string, object>
                {
                    { "partPath", partPath },
                    { "material", actual },
                    { "database", db }
                };
            }
            catch (Exception ex) { throw new BridgeError("MATERIAL_FAILED", "设置材料失败：" + ex.Message); }
            finally
            {
                if (opened) { try { app.CloseDoc(doc.GetTitle()); } catch { } }
            }
        }

        public object AddDrawingProjectionSymbol(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加投影符号。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            double[] center = Point2(Field(p, "center"), "center");
            double x = center[0] / MmPerM;
            double y = center[1] / MmPerM;
            try
            {
                b.Doc.ClearSelection2(true);
                ISheet sheet = drawing.GetCurrentSheet() as ISheet;
                if (sheet != null) drawing.ActivateSheet(sheet.GetName());
                b.Doc.SketchManager.InsertSketch(true);
                b.Doc.SketchManager.AddToDB = true;
                // First-angle projection symbol: frustum on the left, concentric circles on the right.
                double leftX = x - 0.012;
                double neckX = x - 0.004;
                double circleX = x + 0.005;
                b.Doc.SketchManager.CreateLine(leftX, y - 0.002, 0, leftX, y + 0.002, 0);
                b.Doc.SketchManager.CreateLine(leftX, y + 0.002, 0, neckX, y + 0.004, 0);
                b.Doc.SketchManager.CreateLine(neckX, y + 0.004, 0, neckX, y - 0.004, 0);
                b.Doc.SketchManager.CreateLine(neckX, y - 0.004, 0, leftX, y - 0.002, 0);
                b.Doc.SketchManager.CreateCenterLine(x - 0.013, y, 0, x + 0.014, y, 0);
                b.Doc.SketchManager.CreateCircleByRadius(circleX, y, 0, 0.004);
                b.Doc.SketchManager.CreateCircleByRadius(circleX, y, 0, 0.0018);
                b.Doc.SketchManager.CreateCenterLine(circleX, y - 0.005, 0, circleX, y + 0.005, 0);
                b.Doc.SketchManager.AddToDB = false;
                b.Doc.SketchManager.InsertSketch(true);
                return new Dictionary<string, object> { { "center", center }, { "ok", true } };
            }
            catch (Exception ex) { throw new BridgeError("SYMBOL_FAILED", "绘制投影符号失败：" + ex.Message); }
        }

        public object AddDrawingCenterlines(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加中心线。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            object[] items = Field(p, "items") == null ? new object[0] : AsArray(Field(p, "items"), "items");
            try
            {
                b.Doc.ClearSelection2(true);
                ISheet sheet = drawing.GetCurrentSheet() as ISheet;
                if (sheet != null) drawing.ActivateSheet(sheet.GetName());
                b.Doc.SketchManager.InsertSketch(true);
                b.Doc.SketchManager.AddToDB = true;
                foreach (object rawItem in items)
                {
                    Dictionary<string, object> item = Dict(rawItem, "centerline");
                    double[] from = Point2(Field(item, "from"), "from");
                    double[] to = Point2(Field(item, "to"), "to");
                    b.Doc.SketchManager.CreateCenterLine(from[0] / MmPerM, from[1] / MmPerM, 0,
                        to[0] / MmPerM, to[1] / MmPerM, 0);
                }
                b.Doc.SketchManager.AddToDB = false;
                b.Doc.SketchManager.InsertSketch(true);
            }
            catch (Exception ex) { throw new BridgeError("CENTERLINE_FAILED", "绘制中心线失败：" + ex.Message); }
            return new Dictionary<string, object> { { "count", items.Length }, { "ok", true } };
        }

        public object AddDrawingLeaderLines(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以加引线。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            if (drawing == null) throw new BridgeError("NO_DRAWING", "工程图文档不可用。");
            object[] items = Field(p, "items") == null ? new object[0] : AsArray(Field(p, "items"), "items");
            try
            {
                b.Doc.ClearSelection2(true);
                ISheet sheet = drawing.GetCurrentSheet() as ISheet;
                if (sheet != null) drawing.ActivateSheet(sheet.GetName());
                b.Doc.SketchManager.InsertSketch(true);
                b.Doc.SketchManager.AddToDB = true;
                foreach (object rawItem in items)
                {
                    Dictionary<string, object> item = Dict(rawItem, "leader line");
                    double[] from = Point2(Field(item, "from"), "from");
                    double[] to = Point2(Field(item, "to"), "to");
                    double x1 = from[0] / MmPerM, y1 = from[1] / MmPerM;
                    double x2 = to[0] / MmPerM, y2 = to[1] / MmPerM;
                    b.Doc.SketchManager.CreateLine(x1, y1, 0, x2, y2, 0);
                    double dx = x2 - x1, dy = y2 - y1;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    if (length > 1e-6)
                    {
                        double ux = dx / length, uy = dy / length;
                        double px = -uy, py = ux;
                        double ax = x2 - ux * 0.0022, ay = y2 - uy * 0.0022;
                        b.Doc.SketchManager.CreateLine(x2, y2, 0, ax + px * 0.00065, ay + py * 0.00065, 0);
                        b.Doc.SketchManager.CreateLine(x2, y2, 0, ax - px * 0.00065, ay - py * 0.00065, 0);
                    }
                }
                b.Doc.SketchManager.AddToDB = false;
                b.Doc.SketchManager.InsertSketch(true);
            }
            catch (Exception ex) { throw new BridgeError("LEADER_FAILED", "绘制引线失败：" + ex.Message); }
            return new Dictionary<string, object> { { "count", items.Length }, { "ok", true } };
        }

        public object FormatDrawingBomHeader(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到工程图批次。");
            if (b.Kind != "drawing") throw new BridgeError("BAD_REQUEST", "只有工程图批次可以改 BOM 表头。");
            Activate(b);
            IDrawingDoc drawing = b.Doc as IDrawingDoc;
            ITableAnnotation bom = b.BomTable as ITableAnnotation;
            if (drawing == null || bom == null) throw new BridgeError("BOM_FAILED", "没有 BOM 表。");
            double[] position = Point2(Field(p, "position"), "position");
            int totalRows = bom.RowCount;
            int dataRows = totalRows - 1;
            if (dataRows < 2 || bom.ColumnCount < 8)
                throw new BridgeError("BOM_HEADER_FAILED", "BOM 行列数不符合预期。");
            List<double> widths = new List<double>();
            List<double> heights = new List<double>();
            for (int i = 0; i < bom.ColumnCount; i++) widths.Add(bom.GetColumnWidth(i));
            double widthSum = 0;
            for (int i = 0; i < dataRows; i++) heights.Add(bom.GetRowHeight(i));
            foreach (double width in widths) widthSum += width;
            TextFormat tableFormat = null;
            try { tableFormat = bom.GetTextFormat() as TextFormat; } catch { }
            // The native BOM header is one row; J-5 uses a two-row custom header.
            // Keep the BOM data, blank its one-row header, and draw the J-5 header
            // as a separate table exactly over it.
            for (int c = 0; c < bom.ColumnCount; c++)
            {
                try { bom.set_Text(totalRows - 1, c, " "); } catch { }
            }
            for (int r = 0; r < dataRows; r++)
            {
                try { bom.set_Text(r, 5, " "); } catch { }
                try { bom.set_Text(r, 6, " "); } catch { }
            }
            double dataBottom = position[1] / MmPerM;
            foreach (double height in heights) dataBottom -= height;
            TableAnnotation headerTable = null;
            try
            {
                headerTable = drawing.InsertTableAnnotation2(true,
                    position[0] / MmPerM, dataBottom,
                    (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft,
                    "", 2, 8);
            }
            catch (Exception ex) { throw new BridgeError("BOM_HEADER_FAILED", "插入 BOM 表头表失败：" + ex.Message); }
            ITableAnnotation header = headerTable as ITableAnnotation;
            if (header == null) throw new BridgeError("BOM_HEADER_FAILED", "没有生成 BOM 表头表。");
            for (int i = 0; i < widths.Count && i < header.ColumnCount; i++)
                header.SetColumnWidth(i, widths[i], 0);
            for (int i = 0; i < 2; i++) header.SetRowHeight(i, 0.007, 0);
            // J-5 style: single columns span the two header rows; mass columns have
            // 单重/总重 on top and a merged 质量 cell below.
            for (int c = 0; c < 5; c++) header.MergeCells(0, c, 1, c);
            header.MergeCells(0, 7, 1, 7);
            header.MergeCells(1, 5, 1, 6);
            string[] labels = { "序号", "代号", "名称", "数量", "材料" };
            for (int c = 0; c < labels.Length; c++) header.set_Text(0, c, labels[c]);
            header.set_Text(0, 5, "单件");
            header.set_Text(0, 6, "总计");
            header.set_Text(1, 5, "质量");
            header.set_Text(0, 7, "备注");
            if (tableFormat != null)
            {
                for (int r = 0; r < 2; r++)
                    for (int c = 0; c < 8; c++)
                    {
                        try { header.SetCellTextFormat(r, c, false, tableFormat); } catch { }
                    }
            }
            for (int r = 0; r < 2; r++)
                for (int c = 0; c < 8; c++)
                {
                    try { header.set_CellTextHorizontalJustification(r, c, (int)swTextJustification_e.swTextJustificationCenter); } catch { }
                    try { header.set_CellTextVerticalJustification(r, c, (int)swVerticalJustification_e.swVerticalJustificationMiddle); } catch { }
                }
            try { header.SetCellTextOrientation(0, 0, false, false, (int)swTableCellOrientation_e.swTableCellOrientation_Down); } catch { }
            try { header.SetCellTextOrientation(0, 3, false, false, (int)swTableCellOrientation_e.swTableCellOrientation_Down); } catch { }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "headerRows", 2 },
                { "dataRows", dataRows },
                { "headerTop", dataBottom * MmPerM },
                { "narrowWidth", widthSum * MmPerM }
            };
        }

        public object AddMate(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到装配批次。");
            int index = (int)Num(p, "index", -1);
            if (index < 0 || index >= b.Mates.Count) throw new BridgeError("BAD_REQUEST", "配合序号超出范围。");
            MateState mate = b.Mates[index];
            if (mate.Status == "applied") throw new BridgeError("MATE_ALREADY_APPLIED", "配合 " + mate.Label + " 已经加过。");
            Activate(b);
            ClearSelection(b.Doc);
            mate.RefA = ResolveMateRef(b, mate.RefADef, 0, mate.Id);
            mate.RefB = ResolveMateRef(b, mate.RefBDef, 1, mate.Id);
            ISelectionMgr selection = b.Doc.SelectionManager as ISelectionMgr;
            SelectData data = selection.CreateSelectData() as SelectData;
            if (!SelectMateRef(mate.RefA, false, data))
                throw new BridgeError("SELECT_FAILED", "选不中配合 " + mate.Label + " 的第一个引用。");
            if (!SelectMateRef(mate.RefB, true, data))
                throw new BridgeError("SELECT_FAILED", "选不中配合 " + mate.Label + " 的第二个引用。");
            int errorStatus = 0;
            Mate2 created = null;
            try
            {
                created = b.Assembly.AddMate3(mate.MateType, mate.Align, mate.Flip, mate.Distance,
                    0, 0, 0, 0, 0, 0, 0, false, out errorStatus);
            }
            catch (Exception ex)
            {
                throw new BridgeError("MATE_FAILED", "添加配合 " + mate.Label + " 失败：" + ex.Message);
            }
            ClearSelection(b.Doc);
            bool mateSucceeded = created != null &&
                (errorStatus == (int)swAddMateError_e.swAddMateError_NoError || errorStatus == 0);
            if (!mateSucceeded)
            {
                mate.Status = "failed";
                mate.Error = "错误码 " + errorStatus;
                throw new BridgeError("MATE_FAILED", "添加配合 " + mate.Label + " 失败，SolidWorks 返回错误码 " + errorStatus + "。");
            }
            try { b.Doc.ForceRebuild3(false); } catch { }
            IFeature mateFeature = FindLastFeatureOfType(b.Doc, "Mate");
            if (mateFeature == null)
            {
                try
                {
                    IFeature last = b.Doc.FeatureByPositionReverse(0) as IFeature;
                    if (last != null && (last.GetTypeName2() ?? "").IndexOf("Mate", StringComparison.OrdinalIgnoreCase) >= 0)
                        mateFeature = last;
                }
                catch { }
            }
            if (mateFeature != null)
            {
                try { mateFeature.Name = mate.Label; mate.SwName = mateFeature.Name; }
                catch { try { mate.SwName = mateFeature.Name; } catch { } }
            }
            mate.Status = "applied";
            mate.Error = null;
            b.AppliedMates += 1;
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["id"] = mate.Id;
            result["label"] = mate.Label;
            result["type"] = mate.Type;
            result["status"] = mate.Status;
            result["swName"] = mate.SwName;
            result["appliedMates"] = b.AppliedMates;
            result["checkpoint"] = null;
            return result;
        }

        public object Status(Dictionary<string, object> p)
        {
            string path = FindExecutable(Str(p, "solidworksExecutable", null));
            FileVersionInfo info = null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { info = FileVersionInfo.GetVersionInfo(path); } catch { }
            }
            Process[] processes = Process.GetProcessesByName("SLDWORKS");
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["installed"] = !string.IsNullOrEmpty(path);
            result["executable"] = path;
            result["version"] = VersionString(info);
            result["majorVersion"] = info == null ? 0 : info.FileMajorPart;
            result["supportedVersion"] = info != null && info.FileMajorPart >= 29 && info.FileMajorPart <= 31;
            result["running"] = processes != null && processes.Length > 0;
            result["partTemplate"] = FindTemplate(false, Str(p, "partTemplate", null));
            result["drawingTemplate"] = FindTemplate(true, Str(p, "drawingTemplate", null));
            result["assemblyTemplate"] = FindAssemblyTemplate(Str(p, "assemblyTemplate", null));
            result["windows"] = System.Environment.OSVersion.VersionString;
            return result;
        }

        public object InspectPart(Dictionary<string, object> p)
        {
            string partPath = Str(p, "partPath", "");
            if (string.IsNullOrEmpty(partPath)) throw new BridgeError("BAD_REQUEST", "缺少 partPath");
            if (!File.Exists(partPath)) throw new BridgeError("PART_NOT_FOUND", "找不到零件文件：" + partPath);
            Connect(Str(p, "solidworksExecutable", null), true);
            IModelDoc2 existing = app.GetOpenDocumentByName(partPath) as IModelDoc2;
            bool opened = false;
            IModelDoc2 doc = existing;
            if (doc == null)
            {
                int errors = 0, warnings = 0;
                try
                {
                    doc = app.OpenDoc6(partPath, (int)swDocumentTypes_e.swDocPART,
                        (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly, "", ref errors, ref warnings) as IModelDoc2;
                }
                catch (Exception ex)
                {
                    throw new BridgeError("PART_OPEN_FAILED", "读取零件失败：" + ex.Message);
                }
                if (doc == null)
                    throw new BridgeError("PART_OPEN_FAILED", "SolidWorks 打不开这个零件（错误 " + errors + "，警告 " + warnings + "）。");
                opened = true;
            }
            try
            {
                IPartDoc part = doc as IPartDoc;
                if (part == null) throw new BridgeError("PART_OPEN_FAILED", "文件不是零件文档。");
                Dictionary<string, object> result = new Dictionary<string, object>();
                result["title"] = doc.GetTitle();
                result["path"] = doc.GetPathName();
                result["alreadyOpen"] = !opened;
                result["features"] = PartFeatures(doc);
                result["referencePlanes"] = PartFeatureNames(doc, "RefPlane");
                result["referenceAxes"] = PartFeatureNames(doc, "RefAxis");
                object rawBox = part.GetPartBox(true);
                double[] bbox = ReadVector6(rawBox, "part box");
                result["bbox"] = new Dictionary<string, object>
                {
                    {"min", new object[] { Round(bbox[0] * MmPerM, 4), Round(bbox[1] * MmPerM, 4), Round(bbox[2] * MmPerM, 4) }},
                    {"max", new object[] { Round(bbox[3] * MmPerM, 4), Round(bbox[4] * MmPerM, 4), Round(bbox[5] * MmPerM, 4) }}
                };
                object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
                result["solidBodies"] = bodies == null ? 0 : bodies.Length;
                List<object> circles = new List<object>();
                List<object> faces = new List<object>();
                List<object> cylinders = new List<object>();
                if (bodies != null)
                {
                    foreach (object bodyObj in bodies)
                    {
                        IBody2 body = bodyObj as IBody2;
                        if (body == null) continue;
                        object[] edges = body.GetEdges() as object[];
                        if (edges != null)
                        {
                            foreach (object edgeObj in edges)
                            {
                                IEdge edge = edgeObj as IEdge;
                                if (edge == null) continue;
                                ICurve curve = edge.GetCurve() as ICurve;
                                if (curve == null || !curve.IsCircle()) continue;
                                double[] cp = MathArray(curve.CircleParams);
                                if (cp == null || cp.Length < 7) continue;
                                Dictionary<string, object> item = new Dictionary<string, object>();
                                item["diameter"] = Round(cp[6] * 2 * MmPerM, 4);
                                item["center"] = new object[] { Round(cp[0] * MmPerM, 4), Round(cp[1] * MmPerM, 4), Round(cp[2] * MmPerM, 4) };
                                item["axis"] = new object[] { Round(cp[3], 6), Round(cp[4], 6), Round(cp[5], 6) };
                                circles.Add(item);
                            }
                        }
                        object[] faceObjs = body.GetFaces() as object[];
                        if (faceObjs != null)
                        {
                            foreach (object faceObj in faceObjs)
                            {
                                IFace2 face = faceObj as IFace2;
                                if (face == null) continue;
                                ISurface surface = face.GetSurface() as ISurface;
                                if (surface == null) continue;
                                if (surface.IsCylinder())
                                {
                                    double[] cp = MathArray(surface.CylinderParams);
                                    if (cp != null && cp.Length >= 7)
                                    {
                                        Dictionary<string, object> cylinder = new Dictionary<string, object>();
                                        cylinder["diameter"] = Round(cp[6] * 2 * MmPerM, 4);
                                        cylinder["center"] = new object[] { Round(cp[0] * MmPerM, 4), Round(cp[1] * MmPerM, 4), Round(cp[2] * MmPerM, 4) };
                                        cylinder["axis"] = new object[] { Round(cp[3], 6), Round(cp[4], 6), Round(cp[5], 6) };
                                        try { cylinder["area"] = Round(face.GetArea() * 1000000.0, 4); } catch { }
                                        cylinders.Add(cylinder);
                                    }
                                    continue;
                                }
                                if (!surface.IsPlane()) continue;
                                double[] pp = MathArray(surface.PlaneParams);
                                if (pp == null || pp.Length < 6) continue;
                                Dictionary<string, object> item = new Dictionary<string, object>();
                                item["normal"] = new object[] { Round(pp[0], 6), Round(pp[1], 6), Round(pp[2], 6) };
                                item["point"] = new object[] { Round(pp[3] * MmPerM, 4), Round(pp[4] * MmPerM, 4), Round(pp[5] * MmPerM, 4) };
                                try { item["area"] = Round(face.GetArea() * 1000000.0, 4); } catch { }
                                try
                                {
                                    double[] fb = ReadVector6(face.GetBox(), "face box");
                                    item["box"] = new object[]
                                    {
                                        Round(fb[0] * MmPerM, 4), Round(fb[1] * MmPerM, 4), Round(fb[2] * MmPerM, 4),
                                        Round(fb[3] * MmPerM, 4), Round(fb[4] * MmPerM, 4), Round(fb[5] * MmPerM, 4)
                                    };
                                }
                                catch { }
                                faces.Add(item);
                            }
                        }
                    }
                }
                result["circularEdges"] = circles.ToArray();
                result["cylindricalFaces"] = cylinders.ToArray();
                result["planarFaces"] = faces.ToArray();
                return result;
            }
            finally
            {
                if (opened)
                {
                    try { app.CloseDoc(doc.GetTitle()); } catch { }
                }
            }
        }

        private object PartFeatures(IModelDoc2 doc)
        {
            List<object> list = new List<object>();
            IFeature first = doc.FirstFeature() as IFeature;
            int count = 0;
            while (first != null && count < 300)
            {
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["name"] = first.Name;
                item["type"] = first.GetTypeName2();
                list.Add(item);
                first = first.GetNextFeature() as IFeature;
                count++;
            }
            return list.ToArray();
        }

        private object PartFeatureNames(IModelDoc2 doc, string typeName)
        {
            List<object> list = new List<object>();
            IFeature first = doc.FirstFeature() as IFeature;
            while (first != null)
            {
                if (first.GetTypeName2() == typeName) list.Add(first.Name);
                first = first.GetNextFeature() as IFeature;
            }
            return list.ToArray();
        }

        public object BeginBuild(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            if (buildId == "") throw new BridgeError("BAD_REQUEST", "buildId 不能为空");
            if (builds.ContainsKey(buildId)) throw new BridgeError("BUILD_EXISTS", "这个建模批次已经存在。");
            string partTemplate = FindTemplate(false, Str(p, "partTemplate", null));
            if (string.IsNullOrEmpty(partTemplate))
                throw new BridgeError("NO_TEMPLATE", "找不到零件模板。请在插件配置里填写 partTemplate。");
            Connect(Str(p, "solidworksExecutable", null), true);
            object created = null;
            try { created = app.NewDocument(partTemplate, 0, 0, 0); }
            catch (Exception ex) { throw new BridgeError("NEW_PART_FAILED", "新建零件失败：" + ex.Message); }
            IModelDoc2 doc = created as IModelDoc2;
            if (doc == null) throw new BridgeError("NEW_PART_FAILED", "SolidWorks 没有创建出零件。");
            try { doc.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitSystem, (int)swUnitSystem_e.swUnitSystem_MMGS); }
            catch (Exception ex) { Log("unit setting failed: " + ex.Message); }
            BuildState b = new BuildState();
            b.Id = buildId;
            b.Kind = "part";
            b.Name = Str(p, "partName", "part");
            b.Doc = doc;
            b.Title = doc.GetTitle();
            try { b.CurrentPath = doc.GetPathName(); } catch { }
            b.CheckpointDir = Str(p, "checkpointDir", null);
            b.StagingDir = Str(p, "stagingDir", null);
            FindBasePlanes(doc, b);
            AddDatumPlanes(b, p);
            builds[buildId] = b;
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = b.Id;
            result["title"] = b.Title;
            result["partName"] = b.Name;
            result["template"] = partTemplate;
            result["units"] = "mm";
            result["datumPlaneCount"] = b.DatumPlanes.Count;
            return result;
        }

        public object AddFeature(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到建模批次。");
            Dictionary<string, object> feature = Dict(Field(p, "feature"), "feature");
            string id = Str(feature, "id", "");
            string label = Str(feature, "label", null);
            string kind = Str(feature, "kind", "");
            int index = (int)Num(p, "index", 0);
            Activate(b);
            ClearSelection(b.Doc);
            double before = GetVolumeMm3(b);
            int sketchStatus = -1, autoDimStatus = 0;
            IFeature created = null;
            try
            {
                try
                {
                    created = AddFeatureInternal(b, feature, out sketchStatus, out autoDimStatus);
                    if (created == null) throw new BridgeError("FEATURE_FAILED", "SolidWorks 没有创建出特征。", id, false);
                    try { created.Name = string.IsNullOrEmpty(label) ? ("DSH_" + id) : label; } catch { }
                    try { b.Doc.ForceRebuild3(false); } catch { }
                    CheckFeature(b, created, id);
                    double after = GetVolumeMm3(b);
                    if (Math.Abs(after - before) < 0.001)
                        throw new BridgeError("NO_VOLUME_CHANGE", "特征建出来了，但实体体积没有变化，可能没有切到或加到实体上。", id, false);
                    b.FeatureObjects[id] = created;
                }
                catch (BridgeError ex)
                {
                    FeatureRecord failed = new FeatureRecord();
                    failed.Id = id; failed.Kind = kind; failed.Feature = created;
                    failed.SwName = created == null ? null : created.Name;
                    failed.Success = false; failed.Error = ex.Message;
                    failed.SketchStatus = sketchStatus; failed.AutoDimensionStatus = autoDimStatus;
                    if (!b.Features.ContainsKey(id)) { b.Features[id] = failed; b.FeatureOrder.Add(id); }
                    throw;
                }
                FeatureRecord record = new FeatureRecord();
                record.Id = id; record.Kind = kind; record.Feature = created;
                record.SwName = created.Name; record.Success = true;
                record.SketchStatus = sketchStatus; record.AutoDimensionStatus = autoDimStatus;
                b.Features[id] = record;
                b.FeatureOrder.Add(id);
                string checkpoint = null;
                if (!string.IsNullOrEmpty(b.CheckpointDir))
                {
                    checkpoint = Path.Combine(b.CheckpointDir, index.ToString("000") + "_" + Sanitize(id) + ".SLDPRT");
                    try
                    {
                        SaveCopy(b, checkpoint);
                        b.LastCheckpoint = checkpoint;
                    }
                    catch (Exception ex)
                    {
                        Log("checkpoint failed: " + ex.Message);
                    }
                }
                Dictionary<string, object> result = new Dictionary<string, object>();
                result["id"] = id;
                result["kind"] = kind;
                result["success"] = true;
                result["swName"] = record.SwName;
                result["sketchStatus"] = sketchStatus;
                result["autoDimensionStatus"] = autoDimStatus;
                result["volumeBefore"] = Round(before, 3);
                result["volumeAfter"] = Round(GetVolumeMm3(b), 3);
                result["checkpoint"] = checkpoint;
                return result;
            }
            catch (BridgeError)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new BridgeError("FEATURE_FAILED", "添加特征时出错：" + ex.Message, id, false);
            }
        }

        private string Sanitize(string s)
        {
            string result = "";
            foreach (char c in s) result += (char.IsLetterOrDigit(c) || c == '_' || c == '-') ? c : '_';
            return result;
        }

        private object FeatureList(BuildState b)
        {
            List<object> list = new List<object>();
            foreach (string id in b.FeatureOrder)
            {
                FeatureRecord r = b.Features[id];
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["id"] = r.Id;
                item["kind"] = r.Kind;
                item["swName"] = r.SwName;
                item["success"] = r.Success;
                item["error"] = r.Error;
                item["sketchStatus"] = r.SketchStatus;
                item["autoDimensionStatus"] = r.AutoDimensionStatus;
                list.Add(item);
            }
            return list.ToArray();
        }

        public object FinishBuild(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到建模批次。");
            Activate(b);
            try { b.Doc.ForceRebuild3(false); } catch { }
            if (b.Kind == "drawing")
            {
                if (b.DrawingViews.Count == 0) throw new BridgeError("NO_VIEW", "工程图结束，但还没有创建任何视图。");
                Dictionary<string, object> drawingResult = new Dictionary<string, object>();
                drawingResult["buildId"] = buildId;
                drawingResult["kind"] = "drawing";
                drawingResult["metrics"] = DrawingMetrics(b);
                drawingResult["views"] = DrawingViewList(b);
                drawingResult["lastCheckpoint"] = b.LastCheckpoint;
                drawingResult["open"] = true;
                drawingResult["title"] = b.Title;
                return drawingResult;
            }
            if (b.Kind == "assembly")
            {
                if (b.Components.Count == 0) throw new BridgeError("NO_COMPONENT", "装配结束，但装配体里没有组件。");
                if (b.AppliedMates != b.Mates.Count) throw new BridgeError("MATE_PENDING", "还有配合没有完成，不能结束装配。");
                Dictionary<string, object> assemblyResult = new Dictionary<string, object>();
                assemblyResult["buildId"] = buildId;
                assemblyResult["kind"] = "assembly";
                assemblyResult["metrics"] = AssemblyMetrics(b);
                assemblyResult["components"] = ComponentList(b);
                assemblyResult["mates"] = MateList(b);
                assemblyResult["features"] = FeatureList(b);
                assemblyResult["lastCheckpoint"] = b.LastCheckpoint;
                assemblyResult["open"] = true;
                assemblyResult["title"] = b.Title;
                return assemblyResult;
            }
            int bodies = GetBodyCount(b);
            if (bodies == 0) throw new BridgeError("NO_BODY", "建模结束，但零件里没有实体。");
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = buildId;
            result["metrics"] = Metrics(b);
            result["features"] = FeatureList(b);
            result["lastCheckpoint"] = b.LastCheckpoint;
            result["open"] = true;
            result["title"] = b.Title;
            return result;
        }

        public object Inspect(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到建模批次。");
            Activate(b);
            try { b.Doc.ForceRebuild3(false); } catch { }
            List<object> tree = new List<object>();
            IFeature first = b.Doc.FirstFeature() as IFeature;
            int count = 0;
            while (first != null && count < 200)
            {
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["name"] = first.Name;
                item["type"] = first.GetTypeName2();
                bool suppressed = false, warning = false;
                int error = 0;
                try { suppressed = first.IsSuppressed(); } catch { }
                try { error = first.GetErrorCode2(out warning); } catch { }
                item["suppressed"] = suppressed;
                item["error"] = error;
                tree.Add(item);
                first = first.GetNextFeature() as IFeature;
                count++;
            }
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = buildId;
            result["kind"] = b.Kind;
            result["title"] = b.Title;
            result["path"] = b.Doc.GetPathName();
            result["metrics"] = b.Kind == "drawing" ? DrawingMetrics(b) : Metrics(b);
            result["features"] = FeatureList(b);
            if (b.Kind == "assembly")
            {
                result["components"] = ComponentList(b);
                result["mates"] = MateList(b);
            }
            if (b.Kind == "drawing")
            {
                result["views"] = DrawingViewList(b);
            }
            result["tree"] = tree.ToArray();
            result["lastCheckpoint"] = b.LastCheckpoint;
            return result;
        }

        private string FindViewImage(BuildState b, string pngPath, string stagingDir)
        {
            Activate(b);
            string bmpPath = Path.Combine(stagingDir, "preview_" + b.Id + ".bmp");
            bool hideAllOriginal = false;
            bool hideAllChanged = false;
            try
            {
                hideAllOriginal = b.Doc.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes);
                b.Doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, true);
                hideAllChanged = true;
            }
            catch { }
            try
            {
                try { b.Doc.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView); } catch { }
                try { b.Doc.ViewZoomtofit2(); } catch { }
                bool ok = false;
                try { ok = b.Doc.SaveBMP(bmpPath, 1280, 960); }
                catch (Exception ex) { throw new BridgeError("SCREENSHOT_FAILED", "保存视图截图失败：" + ex.Message); }
                if (!ok) throw new BridgeError("SCREENSHOT_FAILED", "SolidWorks 没有保存视图截图。");
                try
                {
                    using (Image image = Image.FromFile(bmpPath))
                    {
                        image.Save(pngPath, ImageFormat.Png);
                    }
                    File.Delete(bmpPath);
                }
                catch (Exception ex)
                {
                    throw new BridgeError("SCREENSHOT_FAILED", "把截图转成 PNG 失败：" + ex.Message);
                }
                return pngPath;
            }
            finally
            {
                if (hideAllChanged)
                {
                    try { b.Doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, hideAllOriginal); }
                    catch { }
                }
            }
        }

        private string FindDrawingImage(BuildState b, string pngPath, string stagingDir)
        {
            Activate(b);
            string bmpPath = Path.Combine(stagingDir, "drawing_preview_" + b.Id + ".bmp");
            try
            {
                IDrawingDoc drawing = b.Doc as IDrawingDoc;
                if (drawing != null) drawing.ViewFullPage();
                else b.Doc.ViewZoomtofit2();
            }
            catch { }
            bool ok = false;
                try { ok = b.Doc.SaveBMP(bmpPath, 2400, 1131); }
            catch (Exception ex) { throw new BridgeError("DRAWING_SCREENSHOT_FAILED", "保存图纸截图失败：" + ex.Message); }
            if (!ok) throw new BridgeError("DRAWING_SCREENSHOT_FAILED", "SolidWorks 没有保存图纸截图。");
            try
            {
                using (Image image = Image.FromFile(bmpPath)) image.Save(pngPath, ImageFormat.Png);
                try { File.Delete(bmpPath); } catch { }
            }
            catch (Exception ex) { throw new BridgeError("DRAWING_SCREENSHOT_FAILED", "把图纸截图转成 PNG 失败：" + ex.Message); }
            return pngPath;
        }

        private string ExportPdf(BuildState b, string pdfPath, string drawingTemplate, string stagingDir)
        {
            if (string.IsNullOrEmpty(drawingTemplate))
                throw new BridgeError("NO_TEMPLATE", "找不到工程图模板，无法生成 PDF 预览。");
            object drawingObj = null;
            IModelDoc2 drawingDocForCleanup = null;
            string drawingPathForCleanup = null;
            try
            {
                drawingObj = app.NewDocument(drawingTemplate, 0, 0, 0);
                IModelDoc2 drawingDoc = drawingObj as IModelDoc2;
                drawingDocForCleanup = drawingDoc;
                IDrawingDoc drawing = drawingObj as IDrawingDoc;
                if (drawingDoc == null || drawing == null)
                    throw new BridgeError("PDF_FAILED", "SolidWorks 没有创建出工程图文档。");
                string modelPath = b.Doc.GetPathName();
                if (string.IsNullOrEmpty(modelPath))
                    throw new BridgeError("PDF_FAILED", "零件还没有保存，无法创建工程图视图。");
                bool views = false;
                try { views = drawing.Create1stAngleViews2(modelPath); }
                catch (Exception ex) { throw new BridgeError("PDF_FAILED", "创建工程图视图失败：" + ex.Message); }
                if (!views) throw new BridgeError("PDF_FAILED", "SolidWorks 没有生成工程图视图。");
                IModelDocExtension ext = drawingDoc.Extension as IModelDocExtension;
                try
                {
                    drawingPathForCleanup = Path.Combine(stagingDir, "preview_" + b.Id + ".SLDDRW");
                    int e2 = 0, w2 = 0;
                    ext.SaveAs3(drawingPathForCleanup, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e2, ref w2);
                }
                catch { }
                int errors = 0, warnings = 0;
                bool saved = ext.SaveAs3(pdfPath, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
                if (!saved) throw new BridgeError("PDF_FAILED", "导出 PDF 失败（错误 " + errors + "，警告 " + warnings + "）。");
                return pdfPath;
            }
            catch (BridgeError) { throw; }
            catch (Exception ex) { throw new BridgeError("PDF_FAILED", "生成 PDF 预览失败：" + ex.Message); }
            finally
            {
                if (drawingDocForCleanup != null)
                {
                    bool closed = false;
                    if (!string.IsNullOrEmpty(drawingPathForCleanup))
                    {
                        try { app.CloseDoc(drawingPathForCleanup); closed = true; }
                        catch { }
                    }
                    try
                    {
                        IModelDoc2 active = app.ActiveDoc as IModelDoc2;
                        if (!closed && active != null && active.GetTitle() == drawingDocForCleanup.GetTitle())
                        {
                            app.CloseDoc("");
                            closed = true;
                        }
                    }
                    catch { }
                    if (!closed)
                    {
                        try { app.CloseDoc(drawingDocForCleanup.GetTitle()); } catch { }
                    }
                }
                try { Activate(b); } catch { }
            }
        }

        public object Export(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) throw new BridgeError("NO_BUILD", "找不到建模批次。");
            string partPath = Str(p, "partPath", null);
            string stepPath = Str(p, "stepPath", null);
            string stlPath = Str(p, "stlPath", null);
            string pdfPath = Str(p, "pdfPath", null);
            string pngPath = Str(p, "pngPath", null);
            string dwgPath = Str(p, "dwgPath", null);
            string drawingTemplate = FindTemplate(true, Str(p, "drawingTemplate", null));
            string stagingDir = Str(p, "stagingDir", Path.GetDirectoryName(partPath));
            bool overwrite = Bool(p, "overwrite", false);
            if (string.IsNullOrEmpty(partPath)) throw new BridgeError("BAD_REQUEST", "缺少 partPath");
            Directory.CreateDirectory(stagingDir);
            Directory.CreateDirectory(Path.GetDirectoryName(partPath));
            string[] targets = new string[] { partPath, stepPath, stlPath, pdfPath, pngPath, dwgPath };
            if (!overwrite)
            {
                foreach (string target in targets)
                {
                    if (!string.IsNullOrEmpty(target) && File.Exists(target))
                        throw new BridgeError("FILE_EXISTS", "目标文件已经存在，而方案不允许覆盖：" + target);
                }
            }
            Activate(b);
            List<object> files = new List<object>();
            List<object> errors = new List<object>();
            if (b.Kind == "drawing")
            {
                SaveDirect(b, partPath);
                try { b.CurrentPath = partPath; b.Title = b.Doc.GetTitle(); } catch { }
                AddFile(files, "slddrw", partPath);
                foreach (string[] pair in new string[][] { new string[] { "pdf", pdfPath }, new string[] { "dwg", dwgPath } })
                {
                    string format = pair[0];
                    string target = pair[1];
                    if (string.IsNullOrEmpty(target)) continue;
                    try
                    {
                        int e = 0, w = 0;
                        bool ok = ((IModelDocExtension)b.Doc.Extension).SaveAs3(target, 0,
                            (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                        if (!ok) throw new Exception("错误 " + e + "，警告 " + w);
                        AddFile(files, format, target);
                    }
                    catch (Exception ex) { AddError(errors, format, ex.Message); }
                }
                if (!string.IsNullOrEmpty(pngPath))
                {
                    try
                    {
                        FindDrawingImage(b, pngPath, stagingDir);
                        AddFile(files, "png", pngPath);
                    }
                    catch (Exception ex) { AddError(errors, "png", ex.Message); }
                }
                Dictionary<string, object> drawingResult = new Dictionary<string, object>();
                drawingResult["buildId"] = buildId;
                drawingResult["kind"] = "drawing";
                drawingResult["files"] = files.ToArray();
                drawingResult["errors"] = errors.ToArray();
                drawingResult["success"] = errors.Count == 0;
                drawingResult["partName"] = b.Name;
                return drawingResult;
            }
            SaveDirect(b, partPath);
            try { b.CurrentPath = partPath; b.Title = b.Doc.GetTitle(); } catch { }
            AddFile(files, b.Kind == "assembly" ? "sldasm" : "sldprt", partPath);

            if (!string.IsNullOrEmpty(stepPath))
            {
                try
                {
                    int e = 0, w = 0;
                    bool ok = ((IModelDocExtension)b.Doc.Extension).SaveAs3(stepPath, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                    if (!ok) throw new Exception("错误 " + e + "，警告 " + w);
                    AddFile(files, "step", stepPath);
                }
                catch (Exception ex) { AddError(errors, "step", ex.Message); }
            }
            if (!string.IsNullOrEmpty(stlPath))
            {
                try
                {
                    int e = 0, w = 0;
                    bool ok = ((IModelDocExtension)b.Doc.Extension).SaveAs3(stlPath, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                    if (!ok) throw new Exception("错误 " + e + "，警告 " + w);
                    AddFile(files, "stl", stlPath);
                }
                catch (Exception ex) { AddError(errors, "stl", ex.Message); }
            }
            if (!string.IsNullOrEmpty(pngPath))
            {
                try
                {
                    Activate(b);
                    FindViewImage(b, pngPath, stagingDir);
                    AddFile(files, "png", pngPath);
                }
                catch (Exception ex) { AddError(errors, "png", ex.Message); }
            }
            if (!string.IsNullOrEmpty(pdfPath))
            {
                try
                {
                    ExportPdf(b, pdfPath, drawingTemplate, stagingDir);
                    AddFile(files, "pdf", pdfPath);
                }
                catch (Exception ex) { AddError(errors, "pdf", ex.Message); }
            }
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["buildId"] = buildId;
            result["kind"] = b.Kind;
            result["files"] = files.ToArray();
            result["errors"] = errors.ToArray();
            result["success"] = errors.Count == 0;
            result["partName"] = b.Name;
            return result;
        }

        private void AddFile(List<object> files, string format, string path)
        {
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["format"] = format;
            item["path"] = path;
            item["bytes"] = File.Exists(path) ? new FileInfo(path).Length : 0;
            files.Add(item);
        }

        private void AddError(List<object> errors, string format, string message)
        {
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["format"] = format;
            item["message"] = message;
            errors.Add(item);
        }

        public object CloseBuild(Dictionary<string, object> p)
        {
            string buildId = Str(p, "buildId", "");
            BuildState b;
            if (!builds.TryGetValue(buildId, out b)) return new Dictionary<string, object> { { "closed", false } };
            builds.Remove(buildId);
            return new Dictionary<string, object> { { "closed", true } };
        }

        public object ListDocuments(Dictionary<string, object> p)
        {
            Connect(Str(p, "solidworksExecutable", null), false);
            List<object> docs = new List<object>();
            IModelDoc2 doc = app.GetFirstDocument() as IModelDoc2;
            while (doc != null)
            {
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["title"] = doc.GetTitle();
                item["path"] = doc.GetPathName();
                item["type"] = doc.GetType();
                bool dirty = false;
                try { dirty = doc.GetSaveFlag(); } catch { }
                item["dirty"] = dirty;
                docs.Add(item);
                doc = doc.GetNext() as IModelDoc2;
            }
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["documents"] = docs.ToArray();
            return result;
        }

        public object CloseDocuments(Dictionary<string, object> p)
        {
            Connect(Str(p, "solidworksExecutable", null), false);
            object[] titles = AsArray(Field(p, "titles"), "titles");
            List<object> closed = new List<object>();
            foreach (object title in titles)
            {
                try
                {
                    app.CloseDoc(Convert.ToString(title));
                    closed.Add(Convert.ToString(title));
                }
                catch (Exception ex) { Log("close doc failed: " + ex.Message); }
            }
            return new Dictionary<string, object> { { "closed", closed.ToArray() } };
        }

        public object CloseDocumentPath(Dictionary<string, object> p)
        {
            Connect(Str(p, "solidworksExecutable", null), false);
            string path = Str(p, "path", null);
            if (string.IsNullOrEmpty(path)) throw new BridgeError("BAD_REQUEST", "缺少 path");
            app.CloseDoc(path);
            return new Dictionary<string, object> { { "closed", path } };
        }

        public object DiscardDocuments(Dictionary<string, object> p)
        {
            Connect(Str(p, "solidworksExecutable", null), false);
            object[] titles = AsArray(Field(p, "titles"), "titles");
            List<object> closed = new List<object>();
            foreach (object title in titles)
            {
                string name = Convert.ToString(title);
                try
                {
                    app.QuitDoc(name);
                    closed.Add(name);
                }
                catch (Exception ex) { Log("discard doc failed: " + ex.Message); }
            }
            return new Dictionary<string, object> { { "closed", closed.ToArray() } };
        }

        public object CaptureDocument(Dictionary<string, object> p)
        {
            Connect(Str(p, "solidworksExecutable", null), false);
            string title = Str(p, "title", null);
            string view = Str(p, "view", "iso");
            string pngPath = Str(p, "pngPath", null);
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(pngPath))
                throw new BridgeError("BAD_REQUEST", "capture_document 需要 title 和 pngPath");
            IModelDoc2 doc = null;
            IModelDoc2 candidate = app.GetFirstDocument() as IModelDoc2;
            while (candidate != null)
            {
                if (candidate.GetTitle() == title) { doc = candidate; break; }
                candidate = candidate.GetNext() as IModelDoc2;
            }
            if (doc == null) throw new BridgeError("NO_DOC", "找不到打开的文档：" + title);
            string viewName = "*Isometric";
            int viewId = (int)swStandardViews_e.swIsometricView;
            if (view == "top") { viewName = "*Top"; viewId = (int)swStandardViews_e.swTopView; }
            else if (view == "front") { viewName = "*Front"; viewId = (int)swStandardViews_e.swFrontView; }
            else if (view == "right") { viewName = "*Right"; viewId = (int)swStandardViews_e.swRightView; }
            int errors = 0;
            app.ActivateDoc3(title, false, 0, ref errors);
            bool originalHide = false;
            bool changed = false;
            try
            {
                originalHide = doc.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes);
                doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, true);
                changed = true;
            }
            catch { }
            Directory.CreateDirectory(Path.GetDirectoryName(pngPath));
            string bmpPath = Path.Combine(Path.GetDirectoryName(pngPath), "capture_" + DateTime.Now.Ticks + ".bmp");
            try
            {
                doc.ShowNamedView2(viewName, viewId);
                doc.ViewZoomtofit2();
                if (!doc.SaveBMP(bmpPath, 1280, 960))
                    throw new BridgeError("SCREENSHOT_FAILED", "SolidWorks 没有保存视图截图。");
                using (Image image = Image.FromFile(bmpPath))
                {
                    image.Save(pngPath, ImageFormat.Png);
                }
                return new Dictionary<string, object>
                {
                    { "title", title }, { "view", view }, { "pngPath", pngPath }
                };
            }
            finally
            {
                if (File.Exists(bmpPath))
                {
                    try { File.Delete(bmpPath); } catch { }
                }
                if (changed)
                {
                    try { doc.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swViewDisplayHideAllTypes, originalHide); }
                    catch { }
                }
            }
        }

        public object PreviewTemplate(Dictionary<string, object> p)
        {
            string templatePath = Str(p, "templatePath", null);
            string sheetFormatPath = Str(p, "sheetFormatPath", null);
            string pdfPath = Str(p, "pdfPath", null);
            string pngPath = Str(p, "pngPath", null);
            if (string.IsNullOrEmpty(templatePath) || !File.Exists(templatePath))
                throw new BridgeError("NO_TEMPLATE", "找不到要预览的模板：" + templatePath);
            Connect(Str(p, "solidworksExecutable", null), true);
            object created = null;
            try { created = app.NewDocument(templatePath, 0, 0, 0); }
            catch (Exception ex) { throw new BridgeError("TEMPLATE_PREVIEW_FAILED", "从模板新建图纸失败：" + ex.Message); }
            IModelDoc2 doc = created as IModelDoc2;
            if (doc == null) throw new BridgeError("TEMPLATE_PREVIEW_FAILED", "SolidWorks 没有创建出图纸。");
            try
            {
                if (!string.IsNullOrEmpty(sheetFormatPath) && File.Exists(sheetFormatPath))
                {
                    IDrawingDoc drawing = doc as IDrawingDoc;
                    ISheet sheet = drawing == null ? null : drawing.GetCurrentSheet() as ISheet;
                    if (sheet != null)
                    {
                        sheet.SetTemplateName(sheetFormatPath);
                        sheet.ReloadTemplate(true);
                    }
                }
                try { doc.ViewZoomtofit2(); } catch { }
                if (!string.IsNullOrEmpty(pdfPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(pdfPath));
                    int errors = 0, warnings = 0;
                    bool ok = ((IModelDocExtension)doc.Extension).SaveAs3(pdfPath, 0,
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
                    if (!ok) throw new BridgeError("TEMPLATE_PREVIEW_FAILED", "模板 PDF 失败（错误 " + errors + "，警告 " + warnings + "）。");
                }
                if (!string.IsNullOrEmpty(pngPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(pngPath));
                    string bmpPath = Path.Combine(Path.GetDirectoryName(pngPath), "template_" + DateTime.Now.Ticks + ".bmp");
                    bool ok = doc.SaveBMP(bmpPath, 1600, 1200);
                    if (!ok) throw new BridgeError("TEMPLATE_PREVIEW_FAILED", "模板 PNG 失败。");
                    using (Image image = Image.FromFile(bmpPath)) image.Save(pngPath, ImageFormat.Png);
                    try { File.Delete(bmpPath); } catch { }
                }
            }
            catch (BridgeError) { throw; }
            catch (Exception ex) { throw new BridgeError("TEMPLATE_PREVIEW_FAILED", "模板预览失败：" + ex.Message); }
            finally
            {
                try { app.CloseDoc(doc.GetTitle()); } catch { }
            }
            return new Dictionary<string, object>
            {
                { "templatePath", templatePath },
                { "pdfPath", pdfPath },
                { "pngPath", pngPath }
            };
        }

        public object Execute(string method, Dictionary<string, object> p)
        {
            if (method == "status") return Status(p);
            if (method == "begin_build") return BeginBuild(p);
            if (method == "begin_assembly") return BeginAssembly(p);
            if (method == "begin_drawing") return BeginDrawing(p);
            if (method == "create_drawing_template") return CreateDrawingTemplate(p);
            if (method == "add_feature") return AddFeature(p);
            if (method == "add_mate") return AddMate(p);
            if (method == "add_drawing_view") return AddDrawingView(p);
            if (method == "add_drawing_section") return AddDrawingSection(p);
            if (method == "insert_drawing_bom") return InsertDrawingBom(p);
            if (method == "add_drawing_balloons") return AddDrawingBalloons(p);
            if (method == "inspect_drawing_aux") return InspectDrawingAux(p);
            if (method == "inspect_sheet_format") return InspectSheetFormat(p);
            if (method == "inspect_title_block_lines") return InspectTitleBlockLines(p);
            if (method == "edit_drawing_title_block") return EditDrawingTitleBlock(p);
            if (method == "set_drawing_bom_data") return SetDrawingBomData(p);
            if (method == "insert_drawing_dimensions") return InsertDrawingDimensions(p);
            if (method == "add_drawing_dimensions") return AddDrawingDimensions(p);
            if (method == "add_drawing_notes") return AddDrawingNotes(p);
            if (method == "set_part_material") return SetPartMaterial(p);
            if (method == "add_drawing_projection_symbol") return AddDrawingProjectionSymbol(p);
            if (method == "add_drawing_centerlines") return AddDrawingCenterlines(p);
            if (method == "add_drawing_leader_lines") return AddDrawingLeaderLines(p);
            if (method == "set_drawing_bom_header") return SetDrawingBomHeader(p);
            if (method == "format_drawing_bom_header") return FormatDrawingBomHeader(p);
            if (method == "finish_build") return FinishBuild(p);
            if (method == "inspect") return Inspect(p);
            if (method == "inspect_part") return InspectPart(p);
            if (method == "export") return Export(p);
            if (method == "close_build") return CloseBuild(p);
            if (method == "list_documents") return ListDocuments(p);
            if (method == "close_documents") return CloseDocuments(p);
            if (method == "close_document_path") return CloseDocumentPath(p);
            if (method == "discard_documents") return DiscardDocuments(p);
            if (method == "capture_document") return CaptureDocument(p);
            if (method == "preview_template") return PreviewTemplate(p);
            throw new BridgeError("BAD_METHOD", "未知命令 " + method);
        }
    }

    public class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Console.InputEncoding = new UTF8Encoding(false);
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch { }
            Bridge bridge = new Bridge();
            JavaScriptSerializer json = new JavaScriptSerializer();
            json.MaxJsonLength = int.MaxValue;
            json.RecursionLimit = 100;
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                string id = null;
                Dictionary<string, object> response = new Dictionary<string, object>();
                try
                {
                    Dictionary<string, object> request = json.DeserializeObject(line) as Dictionary<string, object>;
                    if (request == null) throw new BridgeError("BAD_REQUEST", "请求必须是 JSON 对象");
                    object idObj;
                    if (request.TryGetValue("id", out idObj)) id = Convert.ToString(idObj);
                    string method = Bridge.Str(request, "method", "");
                    Dictionary<string, object> p = request.ContainsKey("params")
                        ? Bridge.Dict(request["params"], "params")
                        : new Dictionary<string, object>();
                    object result = bridge.Execute(method, p);
                    response["id"] = id;
                    response["ok"] = true;
                    response["result"] = result;
                }
                catch (BridgeError ex)
                {
                    Dictionary<string, object> error = new Dictionary<string, object>();
                    error["code"] = ex.Code;
                    error["message"] = ex.Message;
                    if (!string.IsNullOrEmpty(ex.Step)) error["step"] = ex.Step;
                    error["retryable"] = ex.Retryable;
                    response["id"] = id;
                    response["ok"] = false;
                    response["error"] = error;
                }
                catch (Exception ex)
                {
                    Dictionary<string, object> error = new Dictionary<string, object>();
                    error["code"] = "BRIDGE_ERROR";
                    error["message"] = ex.GetType().Name + ": " + ex.Message;
                    error["retryable"] = false;
                    response["id"] = id;
                    response["ok"] = false;
                    response["error"] = error;
                }
                try
                {
                    Console.Out.WriteLine(json.Serialize(response));
                    Console.Out.Flush();
                }
                catch { return 2; }
            }
            return 0;
        }
    }
}
