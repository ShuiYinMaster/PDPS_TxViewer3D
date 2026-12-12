using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using TxViewer3D.Core;
using TxViewer3D.Formats;

namespace TxViewer3D
{
    public sealed class MainForm : Form
    {
        readonly WebView2 _web = new WebView2();
        readonly TreeView _tree = new TreeView();
        readonly StatusStrip _status = new StatusStrip();
        readonly ToolStripStatusLabel _statusMain = new ToolStripStatusLabel("就绪");
        readonly ToolStripStatusLabel _statusRight = new ToolStripStatusLabel("");
        readonly Label _placeholder = new Label();
        readonly Panel _viewport = new Panel();
        readonly SplitContainer _split = new SplitContainer();

        SceneModel _model;
        string _modelDir;
        bool _webReady;
        bool _busy;
        bool _syncingTree;
        string _pendingModel;

        public MainForm(string initialFile = null)
        {
            _pendingModel = initialFile;
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "TxViewer 3D";
            Width = 1360;
            Height = 860;
            MinimumSize = new Size(880, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(18, 23, 34);
            ForeColor = Color.FromArgb(228, 234, 244);
            Font = new Font("Microsoft YaHei UI", 9f);
            AllowDrop = true;
            KeyPreview = true;

            BuildMenu();
            BuildBody();
            BuildStatus();

            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            // Every surface must accept the drop: WebView2 covers the viewport
            // and would otherwise swallow it or navigate to the file.
            foreach (Control target in new Control[] { _web, _viewport, _placeholder, _tree })
            {
                target.AllowDrop = true;
                target.DragEnter += OnDragEnter;
                target.DragDrop += OnDragDrop;
            }

            // Dock order follows z-order: the menu must be laid out before the
            // Fill host, otherwise the toolbar covers it.
            foreach (Control child in Controls)
                if (child is MenuStrip) child.SendToBack();

            Load += async (s, e) =>
            {
                // SplitterDistance only sticks once the control has a size.
                try { _split.SplitterDistance = S(340); } catch { }
                await InitWebViewAsync();
            };
            DpiChanged += (s, e) => ApplyDpiScale();
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 on Win10 2004+, 19 before that.
            int dark = 1;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
        }

        float DpiScale => DeviceDpi / 96f;
        int S(int value) => (int)Math.Round(value * DpiScale);

        void ApplyDpiScale()
        {
            _tree.ItemHeight = S(24);
            _tree.Indent = S(16);
            _status.Font = new Font(Font.FontFamily, 9f);
            _status.Padding = new Padding(S(2), S(1), S(2), S(1));
        }

        void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                bool ok = files != null && files.Length > 0 && ModelLoader.IsSupported(files[0]);
                e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0) OpenFile(files[0]);
        }

        // ------------------------------------------------------------- UI //
        void BuildMenu()
        {
            var menu = new MenuStrip
            {
                BackColor = DarkMenuRenderer.Bar,
                ForeColor = DarkMenuRenderer.Text,
                Renderer = new DarkMenuRenderer(),
                Padding = new Padding(S(8), S(3), 0, S(3)),
                Font = new Font("Microsoft YaHei UI", 9.5f),
                RenderMode = ToolStripRenderMode.Professional,
            };

            var file = new ToolStripMenuItem("文件(&F)");
            file.DropDownItems.Add(Item("打开…", Keys.Control | Keys.O, () => Browse()));
            file.DropDownItems.Add(Item("重新加载", Keys.F5, () => { if (_model != null) OpenFile(_model.SourcePath); }));
            file.DropDownItems.Add(new ToolStripSeparator());
            file.DropDownItems.Add(Item("退出", Keys.Alt | Keys.F4, Close));

            var view = new ToolStripMenuItem("视图(&V)");
            view.DropDownItems.Add(Item("等轴测", Keys.Alt | Keys.D1, () => Call("setView('iso')")));
            view.DropDownItems.Add(Item("前视图", Keys.Alt | Keys.D2, () => Call("setView('front')")));
            view.DropDownItems.Add(Item("俯视图", Keys.Alt | Keys.D3, () => Call("setView('top')")));
            view.DropDownItems.Add(Item("右视图", Keys.Alt | Keys.D4, () => Call("setView('right')")));
            view.DropDownItems.Add(new ToolStripSeparator());
            view.DropDownItems.Add(Item("适应窗口", Keys.Control | Keys.D0, () => Call("reset()")));
            view.DropDownItems.Add(Item("自动旋转", Keys.Alt | Keys.R, () => Call("toggleAuto()")));
            view.DropDownItems.Add(Item("线框叠加", Keys.Alt | Keys.W, () => Call("toggleWire()")));
            view.DropDownItems.Add(Item("包围盒", Keys.Alt | Keys.B, () => Call("toggleBox()")));
            view.DropDownItems.Add(new ToolStripSeparator());
            view.DropDownItems.Add(Item("正交投影", Keys.Alt | Keys.O, () => Call("setProjection('ortho')")));
            view.DropDownItems.Add(Item("透视投影", Keys.Alt | Keys.T, () => Call("setProjection('perspective')")));

            var background = new ToolStripMenuItem("背景色");
            background.DropDownItems.Add(Item("深空", Keys.None, () => Call("setBackground('deep')")));
            background.DropDownItems.Add(Item("石板灰", Keys.None, () => Call("setBackground('slate')")));
            background.DropDownItems.Add(Item("浅灰", Keys.None, () => Call("setBackground('light')")));
            background.DropDownItems.Add(Item("白色", Keys.None, () => Call("setBackground('white')")));
            view.DropDownItems.Add(background);

            view.DropDownItems.Add(new ToolStripSeparator());
            view.DropDownItems.Add(Item("按部件着色", Keys.Alt | Keys.P, () => Call("setColor('part')")));
            view.DropDownItems.Add(Item("材质色", Keys.Alt | Keys.M, () => Call("setColor('auto')")));
            view.DropDownItems.Add(Item("单色金属灰", Keys.Alt | Keys.G, () => Call("setColor('flat')")));
            view.DropDownItems.Add(Item("法线着色", Keys.Alt | Keys.N, () => Call("setColor('normal')")));

            var help = new ToolStripMenuItem("帮助(&H)");
            help.DropDownItems.Add(Item("关于", Keys.None, About));

            menu.Items.AddRange(new ToolStripItem[] { file, view, help });
            MainMenuStrip = menu;
            Controls.Add(menu);
        }

        static ToolStripMenuItem Item(string text, Keys shortcut, Action action)
        {
            var item = new ToolStripMenuItem(text);
            if (shortcut != Keys.None) item.ShortcutKeys = shortcut;
            item.Click += (s, e) => action();
            return item;
        }

        void BuildBody()
        {
            var toolbar = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                BackColor = DarkMenuRenderer.Bar,
                ForeColor = DarkMenuRenderer.Text,
                Renderer = new DarkMenuRenderer(),
                Padding = new Padding(S(8), S(5), S(8), S(5)),
                ImageScalingSize = new Size(S(16), S(16)),
            };
            toolbar.Items.Add(Button("打开", "打开 3D 文件 (Ctrl+O)", () => Browse(), true));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(Button("等轴测", "等轴测视图 (1)", () => Call("setView('iso')"), false));
            toolbar.Items.Add(Button("前", "前视图 (2)", () => Call("setView('front')"), false));
            toolbar.Items.Add(Button("上", "俯视图 (3)", () => Call("setView('top')"), false));
            toolbar.Items.Add(Button("右", "右视图 (4)", () => Call("setView('right')"), false));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(Button("适应", "适应窗口 (F)", () => Call("reset()"), false));
            toolbar.Items.Add(Button("线框", "线框叠加 (W)", () => Call("toggleWire()"), false));
            toolbar.Items.Add(Button("包围盒", "包围盒 (B)", () => Call("toggleBox()"), false));
            toolbar.Items.Add(Button("旋转", "自动旋转 (R)", () => Call("toggleAuto()"), false));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(Button("部件色", "按部件分配颜色，便于区分装配体", () => Call("setColor('part')"), false));
            toolbar.Items.Add(Button("正交", "切换正交 / 透视投影 (Alt+O)", () => Call("toggleProjection()"), false));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(Button("材质色", "使用文件里的颜色（默认）", () => Call("setColor('auto')"), false));
            toolbar.Items.Add(Button("单色", "统一金属灰", () => Call("setColor('flat')"), false));
            toolbar.Items.Add(Button("法线", "按法线着色", () => Call("setColor('normal')"), false));

            var split = _split;
            split.Dock = DockStyle.Fill;
            split.FixedPanel = FixedPanel.Panel1;
            split.SplitterWidth = 1;
            split.BackColor = DarkMenuRenderer.Line;
            split.Panel1MinSize = S(170);
            split.SplitterDistance = S(340);

            split.Panel1.BackColor = Color.FromArgb(22, 28, 41);
            split.Panel2.BackColor = Color.FromArgb(16, 21, 32);
            _tree.Dock = DockStyle.Fill;
            _tree.BorderStyle = BorderStyle.None;
            _tree.BackColor = Color.FromArgb(22, 28, 41);
            _tree.ForeColor = DarkMenuRenderer.Text;
            _tree.CheckBoxes = true;
            _tree.HideSelection = false;
            _tree.ItemHeight = S(24);
            _tree.Indent = S(16);
            _tree.FullRowSelect = true;
            _tree.ShowLines = false;
            _tree.ShowLines = false;
            _tree.ShowPlusMinus = true;
            _tree.ShowRootLines = false;
            _tree.AfterCheck += (s, e) => OnTreeCheck(e.Node);
            split.Panel1.Controls.Add(_tree);

            _viewport.Dock = DockStyle.Fill;
            _viewport.BackColor = Color.FromArgb(16, 21, 32);
            _placeholder.Dock = DockStyle.Fill;
            _placeholder.TextAlign = ContentAlignment.MiddleCenter;
            _placeholder.ForeColor = Color.FromArgb(138, 152, 172);
            _placeholder.Text = "把 CGR / JT / 3DXML / STEP 文件拖到窗口任意位置\n或按 Ctrl+O 打开";
            _placeholder.Font = new Font("Microsoft YaHei UI", 11.5f);
            _placeholder.AllowDrop = true;
            _placeholder.DragEnter += OnDragEnter;
            _placeholder.DragDrop += OnDragDrop;
            _web.Dock = DockStyle.Fill;
            _web.Visible = false;
            _viewport.Controls.Add(_web);
            _viewport.Controls.Add(_placeholder);
            split.Panel2.Controls.Add(_viewport);

            var host = new Panel { Dock = DockStyle.Fill };
            host.Controls.Add(split);
            host.Controls.Add(toolbar);
            Controls.Add(host);
        }

        static ToolStripButton Button(string text, string tip, Action action, bool bold)
        {
            var button = new ToolStripButton(text)
            {
                ToolTipText = tip,
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AutoSize = true,
                Margin = new Padding(2, 0, 2, 0),
                Font = new Font("Microsoft YaHei UI", 9f, bold ? FontStyle.Bold : FontStyle.Regular),
            };
            button.Click += (s, e) => action();
            return button;
        }

        void BuildStatus()
        {
            _status.BackColor = DarkMenuRenderer.Bar;
            _status.ForeColor = Color.FromArgb(168, 180, 198);
            _status.SizingGrip = false;
            _status.Padding = new Padding(S(8), S(2), S(8), S(2));
            _statusMain.Spring = true;
            _statusMain.TextAlign = ContentAlignment.MiddleLeft;
            _statusMain.ForeColor = Color.FromArgb(200, 210, 226);
            _statusRight.ForeColor = Color.FromArgb(150, 163, 182);
            _status.Items.Add(_statusMain);
            _status.Items.Add(_statusRight);
            Controls.Add(_status);
        }

        // -------------------------------------------------------- WebView //
        async Task InitWebViewAsync()
        {
            try
            {
                // A fresh folder per run: WebView2 keeps a handle on the page it
                // already loaded, so overwriting viewer.html in place fails.
                _modelDir = Workspace.NewDirectory("run");

                string html = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "viewer.html");
                if (!File.Exists(html))
                    throw new FileNotFoundException("缺少 Assets/viewer.html", html);
                File.WriteAllBytes(Path.Combine(_modelDir, "viewer.html"), File.ReadAllBytes(html));

                var options = new CoreWebView2EnvironmentOptions();
                var browserArgs = new List<string>();
                string debugPort = Environment.GetEnvironmentVariable("TXVIEWER_DEBUG_PORT");
                if (!string.IsNullOrWhiteSpace(debugPort))
                    browserArgs.Add("--remote-debugging-port=" + debugPort);
                string extra = Environment.GetEnvironmentVariable("TXVIEWER_BROWSER_ARGS");
                if (!string.IsNullOrWhiteSpace(extra)) browserArgs.Add(extra);
                if (browserArgs.Count > 0) options.AdditionalBrowserArguments = string.Join(" ", browserArgs);

                var env = await CoreWebView2Environment.CreateAsync(
                    null, Path.Combine(Workspace.Root, "webview"), options);
                await _web.EnsureCoreWebView2Async(env);
                FormClosing += (s3, e3) => { try { Directory.Delete(_modelDir, true); } catch { } };

                _web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "txviewer.local", _modelDir, CoreWebView2HostResourceAccessKind.Allow);
                _web.CoreWebView2.Settings.AreDevToolsEnabled = true;
                _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                // Let the host handle drops instead of navigating to the file.
                _web.AllowExternalDrop = false;
                _web.CoreWebView2.WebMessageReceived += OnWebMessage;
                _web.CoreWebView2.NavigationCompleted += (s2, e2) =>
                    Trace($"navigation success={e2.IsSuccess} status={e2.WebErrorStatus} url={_web.CoreWebView2.Source}");
                _web.CoreWebView2.ProcessFailed += (s2, e2) =>
                    Trace($"process failed: {e2.ProcessFailedKind}");

                _web.CoreWebView2.Navigate("https://txviewer.local/viewer.html");
                _webReady = true;

                if (_pendingModel != null)
                {
                    var pending = _pendingModel;
                    _pendingModel = null;
                    OpenFile(pending);
                }
            }
            catch (Exception e)
            {
                Trace("init failed: " + e);
                _placeholder.Text = "无法初始化 3D 视图（WebView2）：\n" + e.Message;
            }
        }

        void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                Trace("msg " + e.WebMessageAsJson);
                using (var doc = JsonDocument.Parse(e.WebMessageAsJson))
                {
                    var root = doc.RootElement;
                    string type = root.TryGetProperty("type", out var t) ? t.GetString() : "";
                    if (type == "ready")
                    {
                        _web.Visible = true;
                        _placeholder.Visible = false;
                        if (_pendingModel != null)
                        {
                            var pending = _pendingModel;
                            _pendingModel = null;
                            OpenFile(pending);
                        }
                    }
                    else if (type == "loaded")
                    {
                        long tris = root.TryGetProperty("triangles", out var tc) ? tc.GetInt64() : 0;
                        SetStatus($"渲染完成  ·  {tris:N0} 三角形");
                        MaybeSnapshot();
                    }
                    else if (type == "error")
                    {
                        string message = root.TryGetProperty("message", out var m) ? m.GetString() : "未知错误";
                        SetStatus("渲染失败：" + message);
                    }
                }
            }
            catch { }
        }

        static void Trace(string message)
        {
            string path = Environment.GetEnvironmentVariable("TXVIEWER_TRACE");
            if (string.IsNullOrEmpty(path)) return;
            try { File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine); }
            catch { }
        }

        void Call(string script)
        {
            if (!_webReady || _web.CoreWebView2 == null) return;
            try { _web.CoreWebView2.ExecuteScriptAsync(script); } catch { }
        }

        /// <summary>Diagnostic hook: TXVIEWER_SNAPSHOT=&lt;png&gt; captures the rendered
        /// view once a model loads (used for automated verification).</summary>
        async void MaybeSnapshot()
        {
            string target = Environment.GetEnvironmentVariable("TXVIEWER_SNAPSHOT");
            if (string.IsNullOrWhiteSpace(target)) return;
            try
            {
                await Task.Delay(1200);
                using (var stream = new MemoryStream())
                {
                    await _web.CoreWebView2.CapturePreviewAsync(
                        CoreWebView2CapturePreviewImageFormat.Png, stream);
                    File.WriteAllBytes(target, stream.ToArray());
                }
                string uiShot = Environment.GetEnvironmentVariable("TXVIEWER_UISHOT");
                if (!string.IsNullOrEmpty(uiShot))
                {
                    using (var bitmap = new Bitmap(Width, Height))
                    {
                        DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height));
                        bitmap.Save(uiShot, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                if (Environment.GetEnvironmentVariable("TXVIEWER_SNAPSHOT_EXIT") == "1")
                    BeginInvoke(new Action(Close));
            }
            catch (Exception e) { Trace("snapshot failed: " + e); }
        }

        // --------------------------------------------------------- Load //
        void Browse()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "打开 3D 文件",
                Filter = ModelLoader.Filter,
                CheckFileExists = true,
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK) OpenFile(dialog.FileName);
            }
        }

        async void OpenFile(string path)
        {
            if (_busy) return;
            if (!_webReady)
            {
                _pendingModel = path;
                return;
            }
            if (!ModelLoader.IsSupported(path))
            {
                MessageBox.Show(this, "不支持的格式：" + Path.GetExtension(path), "TxViewer 3D",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _busy = true;
            UseWaitCursor = true;
            SetStatus("正在解码 " + Path.GetFileName(path) + " …");
            _tree.Nodes.Clear();

            try
            {
                var model = await Task.Run(() => ModelLoader.Load(path));
                _model = model;
                Text = $"TxViewer 3D — {model.FileName}";

                string binPath = Path.Combine(_modelDir, "model.bin");
                await Task.Run(() => WriteModelBin(model, binPath));

                PopulateTree(model);
                ShowSummary(model);
                Call($"loadModel('model.bin?t={DateTime.Now.Ticks}')");
            }
            catch (Exception e)
            {
                SetStatus("失败：" + e.Message);
                Trace("load failed: " + e);
                if (Environment.GetEnvironmentVariable("TXVIEWER_NO_DIALOG") != "1")
                    MessageBox.Show(this, e.Message, "无法打开文件", MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (_model == null) _placeholder.Visible = true;
            }
            finally
            {
                _busy = false;
                UseWaitCursor = false;
            }
        }

        void PopulateTree(SceneModel model)
        {
            _tree.BeginUpdate();
            _tree.Nodes.Clear();

            if (model.Root != null)
            {
                var tree = BuildTreeNode(model.Root);
                _tree.Nodes.Add(tree);
                ExpandLevels(tree, 3);
            }
            else
            {
                var root = new TreeNode($"{model.FileName}   ({model.Format})") { ToolTipText = model.SourcePath };
                foreach (var part in model.Parts)
                {
                    root.Nodes.Add(new TreeNode(part.Name)
                    {
                        Tag = part,
                        Checked = part.Visible,
                        ToolTipText = $"{part.TriangleCount:N0} 面 · {part.Vertices.Count:N0} 顶点",
                    });
                }
                _tree.Nodes.Add(root);
                root.Expand();
            }

            _tree.EndUpdate();
        }

        static TreeNode BuildTreeNode(SceneNode node)
        {
            var tree = new TreeNode(node.Name)
            {
                Tag = node,
                Checked = node.Visible,
                ToolTipText = node.Part != null
                    ? $"{node.Part.Name} · {node.Part.Vertices.Count:N0} 顶点"
                    : $"{node.CountParts()} 个几何",
            };
            foreach (var child in node.Children)
                tree.Nodes.Add(BuildTreeNode(child));
            return tree;
        }

        static void ExpandLevels(TreeNode node, int levels)
        {
            if (levels <= 0) return;
            node.Expand();
            foreach (TreeNode child in node.Nodes) ExpandLevels(child, levels - 1);
        }

        void OnTreeCheck(TreeNode node)
        {
            if (_syncingTree || node == null) return;
            _syncingTree = true;
            try
            {
                if (node.Tag is SceneNode sceneNode)
                {
                    SetSubtreeChecked(node, node.Checked);
                    SetSubtreeVisible(sceneNode, node.Checked);
                    CallParts(sceneNode.AllParts(), node.Checked);
                }
                else if (node.Tag is MeshPart part)
                {
                    part.Visible = node.Checked;
                    Call($"setPartVisible({_model.Parts.IndexOf(part)}, {node.Checked.ToString().ToLowerInvariant()})");
                }
            }
            finally { _syncingTree = false; }
        }

        static void SetSubtreeChecked(TreeNode node, bool value)
        {
            node.Checked = value;
            foreach (TreeNode child in node.Nodes) SetSubtreeChecked(child, value);
        }

        static void SetSubtreeVisible(SceneNode node, bool visible)
        {
            node.Visible = visible;
            if (node.Part != null) node.Part.Visible = visible;
            foreach (var child in node.Children) SetSubtreeVisible(child, visible);
        }

        void CallParts(IEnumerable<MeshPart> parts, bool visible)
        {
            var indices = new List<int>();
            foreach (var part in parts)
            {
                int index = _model.Parts.IndexOf(part);
                if (index >= 0) indices.Add(index);
            }
            if (indices.Count == 0) return;
            Call($"setPartsVisible([{string.Join(",", indices)}], {visible.ToString().ToLowerInvariant()})");
        }

        void ShowSummary(SceneModel model)
        {
            var extent = model.Extent;
            SetStatus($"{model.Format}  ·  {model.TriangleCount:N0} 三角形  ·  {model.VertexCount:N0} 顶点  ·  " +
                      $"{model.Parts.Count} 部件  ·  {model.DecodeMilliseconds:N0} ms");
            _statusRight.Text = $"{extent.X:0.#} × {extent.Y:0.#} × {extent.Z:0.#} mm";
            Text = $"TxViewer 3D — {model.FileName}  [{model.Format}]";

            if (model.Warnings.Count > 0 || model.Notices.Count > 0)
            {
                var parts = new List<string>();
                parts.AddRange(model.Notices);
                parts.AddRange(model.Warnings.Take(6).Select(w => "· " + w));
                _statusMain.ToolTipText = string.Join(Environment.NewLine, parts);
            }
        }

        void SetStatus(string text) => _statusMain.Text = text;

        // -------------------------------------------------------- binary //
        /// <summary>
        /// MSH2 payload: header JSON + float32 positions + uint32 indices +
        /// uint8 RGB per triangle. Written once per load, fetched by the page.
        /// </summary>
        static void WriteModelBin(SceneModel model, string path)
        {
            var parts = new List<object>();
            var positions = new MemoryStream();
            var indices = new MemoryStream();
            var colours = new MemoryStream();

            int baseVertex = 0;
            foreach (var part in model.Parts)
            {
                int firstTriangle = (int)(indices.Length / 12);
                foreach (var v in part.Vertices)
                {
                    positions.Write(BitConverter.GetBytes(v.X), 0, 4);
                    positions.Write(BitConverter.GetBytes(v.Y), 0, 4);
                    positions.Write(BitConverter.GetBytes(v.Z), 0, 4);
                }
                foreach (int index in part.Indices)
                    indices.Write(BitConverter.GetBytes(index + baseVertex), 0, 4);

                bool hasColour = part.Colors.Count == part.TriangleCount;
                for (int i = 0; i < part.TriangleCount; i++)
                {
                    int colour = hasColour ? part.Colors[i] : 0xA8ACB4;
                    colours.WriteByte((byte)((colour >> 16) & 0xFF));
                    colours.WriteByte((byte)((colour >> 8) & 0xFF));
                    colours.WriteByte((byte)(colour & 0xFF));
                }

                parts.Add(new
                {
                    name = part.Name,
                    vertices = part.Vertices.Count,
                    triangles = part.TriangleCount,
                    firstVertex = baseVertex,
                    firstTriangle,
                    hasColour,
                });
                baseVertex += part.Vertices.Count;
            }

            var header = new
            {
                format = model.Format,
                name = model.FileName,
                vertices = baseVertex,
                triangles = model.TriangleCount,
                parts,
                bboxMin = new[] { model.Min.X, model.Min.Y, model.Min.Z },
                bboxMax = new[] { model.Max.X, model.Max.Y, model.Max.Z },
            };
            byte[] headerBytes = JsonSerializer.SerializeToUtf8Bytes(header);
            int padding = (4 - headerBytes.Length % 4) % 4;

            using (var output = File.Create(path))
            using (var writer = new BinaryWriter(output))
            {
                writer.Write(System.Text.Encoding.ASCII.GetBytes("MSH2"));
                writer.Write(headerBytes.Length);
                writer.Write(headerBytes);
                for (int i = 0; i < padding; i++) writer.Write((byte)0x20);
                positions.Position = 0; positions.CopyTo(output);
                indices.Position = 0; indices.CopyTo(output);
                colours.Position = 0; colours.CopyTo(output);
            }
        }

        // --------------------------------------------------------- misc //
        void About()
        {
            MessageBox.Show(this,
                "TxViewer 3D 1.0\n\n" +
                "支持 CGR / JT / 3DXML / STEP / STL / OBJ。\n" +
                "CGR 与 3DXML 复用 TxTools 的 CFV2/CFV3 解码器，\n" +
                "STEP 通过 TxTools.StepReader（OpenCascade）三角化。\n\n" +
                "左键旋转 · 右键平移 · 滚轮缩放",
                "关于 TxViewer 3D", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>
    /// Dark toolstrip renderer. The stock professional renderer paints item text
    /// with SystemColors.MenuText (black), which is invisible on a dark bar, so
    /// text and arrows are painted explicitly here.
    /// </summary>
    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        internal static readonly Color Bar = Color.FromArgb(26, 33, 48);
        internal static readonly Color Drop = Color.FromArgb(30, 38, 55);
        internal static readonly Color Line = Color.FromArgb(48, 60, 82);
        internal static readonly Color Text = Color.FromArgb(232, 238, 248);
        internal static readonly Color TextDim = Color.FromArgb(130, 143, 163);
        internal static readonly Color Hot = Color.FromArgb(48, 82, 146);

        public DarkMenuRenderer() : base(new DarkColours()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? TextDim : (e.Item.Selected ? Color.White : Text);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item != null && e.Item.Enabled ? Text : TextDim;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            var bounds = new Rectangle(Point.Empty, item.Size);
            Color colour;
            if (item.Selected) colour = Hot;
            else if (item.IsOnDropDown) colour = Drop;
            else colour = Bar;
            using (var brush = new SolidBrush(colour))
                e.Graphics.FillRectangle(brush, bounds);

            if (item.Selected && !item.IsOnDropDown)
            {
                using (var pen = new Pen(Color.FromArgb(90, 140, 230)))
                    e.Graphics.DrawLine(pen, 0, bounds.Height - 2, bounds.Width, bounds.Height - 2);
            }
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            var colour = e.ToolStrip is MenuStrip ? Bar : Drop;
            using (var brush = new SolidBrush(colour))
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is MenuStrip) return;
            using (var pen = new Pen(Line))
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Line))
                e.Graphics.DrawLine(pen, 6, y, e.Item.Width - 6, y);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (var brush = new SolidBrush(Drop))
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        sealed class DarkColours : ProfessionalColorTable
        {
            public override Color MenuItemSelected => Hot;
            public override Color MenuItemSelectedGradientBegin => Hot;
            public override Color MenuItemSelectedGradientEnd => Hot;
            public override Color MenuItemBorder => Hot;
            public override Color MenuItemPressedGradientBegin => Drop;
            public override Color MenuItemPressedGradientMiddle => Drop;
            public override Color MenuItemPressedGradientEnd => Drop;
            public override Color MenuBorder => Line;
            public override Color ToolStripDropDownBackground => Drop;
            public override Color ToolStripGradientBegin => Bar;
            public override Color ToolStripGradientMiddle => Bar;
            public override Color ToolStripGradientEnd => Bar;
            public override Color ImageMarginGradientBegin => Drop;
            public override Color ImageMarginGradientMiddle => Drop;
            public override Color ImageMarginGradientEnd => Drop;
            public override Color SeparatorDark => Line;
            public override Color SeparatorLight => Line;
            public override Color ButtonSelectedHighlight => Hot;
            public override Color ButtonSelectedBorder => Hot;
            public override Color ButtonSelectedGradientBegin => Hot;
            public override Color ButtonSelectedGradientEnd => Hot;
            public override Color ButtonPressedGradientBegin => Hot;
            public override Color ButtonPressedGradientEnd => Hot;
            public override Color ButtonCheckedGradientBegin => Hot;
            public override Color ButtonCheckedGradientEnd => Hot;
        }
    }
}
