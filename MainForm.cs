using System.Numerics;
using System.Windows.Forms;
using System.Drawing;

namespace Sm3dwEditor;

using Dict = System.Collections.Generic.Dictionary<string, object>;

public sealed class MainForm : Form
{
    Level _level;
    List<Level.Obj> _objs = new();
    Level.Obj? _selected;

    readonly GlViewport _vp = new() { Dock = DockStyle.Fill };
    readonly Panel _overlay = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 26, 30), Visible = false };
    readonly Label _overlayLbl = new() { Dock = DockStyle.Top, Height = 30, ForeColor = Color.Gainsboro, TextAlign = ContentAlignment.MiddleCenter };
    readonly ProgressBar _overlayBar = new() { Dock = DockStyle.Bottom, Height = 20, Style = ProgressBarStyle.Marquee };
    readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false,
        BackColor = Color.FromArgb(44, 46, 54), ForeColor = Color.FromArgb(226, 228, 234), BorderStyle = BorderStyle.None };
    readonly Dictionary<(string, string), NumericUpDown> _spins = new();
    ToolStripMenuItem _wireItem;
    readonly Label _idLbl = new() { Text = "-", AutoSize = true };
    readonly Label _modelLbl = new() { Text = "-", AutoSize = true, MaximumSize = new Size(240, 0) };

    public MainForm(string path)
    {
        Text = "CATSEYE — SM3DW Level Editor";
        Width = 1280; Height = 800;
        BackColor = Theme.Bg0;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9f);
        try
        {
            string ico = Path.Combine(AppContext.BaseDirectory, "catseye.ico");
            if (File.Exists(ico)) Icon = new Icon(ico);
        }
        catch { /* icon is cosmetic */ }

        // ---- right side panel ----
        var right = new Panel { Dock = DockStyle.Right, Width = 300, Padding = new Padding(8), BackColor = Theme.Bg1 };
        var rightLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Bg1 };
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _list.SelectedIndexChanged += (_, _) => OnRow(_list.SelectedIndex);
        rightLayout.Controls.Add(WrapLabeled("Objects", _list), 0, 0);
        rightLayout.Controls.Add(BuildProps(), 0, 1);

        var btns = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, BackColor = Theme.Bg1 };
        btns.Controls.Add(MakeButton("Duplicate", Duplicate));
        btns.Controls.Add(MakeButton("Delete", DeleteSel));
        var saveBtn = MakeButton("Save", SaveLevel);
        saveBtn.BackColor = Theme.Accent; saveBtn.ForeColor = Theme.Ink;
        saveBtn.FlatAppearance.BorderColor = Theme.Accent;
        saveBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(255, 200, 90);
        btns.Controls.Add(saveBtn);
        btns.Controls.Add(MakeButton("Open…", OpenDialog));
        rightLayout.Controls.Add(btns, 0, 2);
        right.Controls.Add(rightLayout);

        // loading overlay (swapped in front of the GL viewport while a level loads)
        var box = new Panel { Width = 400, Height = 64, Anchor = AnchorStyles.None };
        _overlayLbl.Font = new Font(Font.FontFamily, 11);
        box.Controls.Add(_overlayLbl);
        box.Controls.Add(_overlayBar);
        _overlay.Controls.Add(box);
        _overlay.Resize += (_, _) => { box.Left = (_overlay.Width - box.Width) / 2; box.Top = (_overlay.Height - box.Height) / 2; };

        Controls.Add(_vp);
        Controls.Add(_overlay);
        Controls.Add(right);

        var menu = BuildMenu();
        menu.Renderer = new Theme.DarkMenu();
        menu.BackColor = Theme.Bg0; menu.ForeColor = Theme.Text;
        Controls.Add(menu);
        MainMenuStrip = menu;
        Controls.SetChildIndex(_vp, Controls.Count - 1); // keep the fill viewport at the back

        _vp.ObjectsProvider = () => _objs;
        _vp.Picked += o => { var i = _objs.FindIndex(x => ReferenceEquals(x.Data, o.Data)); if (i >= 0) _list.SelectedIndex = i; };
        _vp.TransformChanged += () => { if (_selected is not null) ReloadSpins(_selected.Value.Data); };

        if (path != null && File.Exists(path)) LoadLevel(path);
    }

    MenuStrip BuildMenu()
    {
        var menu = new MenuStrip { Dock = DockStyle.Top };

        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add("Open…\tCtrl+O", null, (_, _) => OpenDialog());
        file.DropDownItems.Add("Save\tCtrl+S", null, (_, _) => SaveLevel());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Change RomFS folders…", null, (_, _) =>
        {
            if (Program.ChangeFolders())
                MessageBox.Show("Saved. New folders will be used from now on.", "RomFS folders");
        });
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Exit", null, (_, _) => Close());
        menu.Items.Add(file);

        var levels = new ToolStripMenuItem("Levels");
        levels.DropDownItems.Add("Browse all levels…\tCtrl+L", null, (_, _) => OpenLevelPicker());
        menu.Items.Add(levels);

        var opts = new ToolStripMenuItem("Options");
        ToolStripMenuItem Toggle(string text, bool initial, Action<bool> apply)
        {
            var item = new ToolStripMenuItem(text) { CheckOnClick = true, Checked = initial };
            item.CheckedChanged += (_, _) => { apply(item.Checked); _vp.Invalidate(); };
            opts.DropDownItems.Add(item);
            return item;
        }
        Toggle("Textures", true, v => _vp.ShowTextures = v);
        Toggle("Show sky dome", false, v => _vp.ShowSky = v);
        Toggle("Play animations", true, v => _vp.PlayAnimation = v);
        Toggle("Backface culling", true, v => _vp.CullBackfaces = v);
        _wireItem = Toggle("Wireframe\tF", false, v => _vp.Wireframe = v);
        menu.Items.Add(opts);

        return menu;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.O: OpenDialog(); return true;
            case Keys.Control | Keys.S: SaveLevel(); return true;
            case Keys.Control | Keys.L: OpenLevelPicker(); return true;
            case Keys.F:
                if (_wireItem != null) { _wireItem.Checked = !_wireItem.Checked; return true; }
                break;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void OpenLevelPicker()
    {
        using var picker = new LevelPicker(Program.RomfsStage);
        if (picker.ShowDialog(this) == DialogResult.OK && picker.SelectedPath != null)
            LoadLevel(picker.SelectedPath);
    }

    Control WrapLabeled(string title, Control c)
    {
        var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 0, 0, 8), BackColor = Theme.Bg1 };
        var l = new Label { Text = title.ToUpperInvariant(), Dock = DockStyle.Top, ForeColor = Theme.Accent,
            AutoSize = false, Height = 22, Font = new Font("Segoe UI", 8f, FontStyle.Bold), Padding = new Padding(2, 4, 0, 2) };
        c.Dock = DockStyle.Fill;
        p.Controls.Add(c); p.Controls.Add(l);
        return p;
    }

    Control BuildProps()
    {
        var g = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, BackColor = Theme.Bg1 };
        void AddRow(string cap, Control ctl)
        {
            var l = new Label { Text = cap, AutoSize = true, ForeColor = Theme.Dim, Anchor = AnchorStyles.Left, Margin = new Padding(2, 6, 8, 2) };
            g.Controls.Add(l); g.Controls.Add(ctl);
        }
        AddRow("Id", _idLbl); AddRow("Model", _modelLbl);
        foreach (var grp in new[] { "Translate", "Rotate", "Scale" })
            foreach (var ax in new[] { "X", "Y", "Z" })
            {
                var sb = new NumericUpDown
                {
                    Minimum = -10_000_000, Maximum = 10_000_000, DecimalPlaces = 3,
                    Increment = grp == "Translate" ? 10 : (decimal)0.1, Width = 140,
                    BackColor = Theme.Bg2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle
                };
                var key = (grp, ax);
                sb.ValueChanged += (_, _) => OnEdit(key);
                _spins[key] = sb;
                AddRow($"{grp}.{ax}", sb);
            }
        _idLbl.ForeColor = _modelLbl.ForeColor = Theme.Text;
        return WrapLabeled("Properties", g);
    }

    Button MakeButton(string txt, Action fn)
    {
        var b = new Button { Text = txt, AutoSize = true };
        Theme.StyleButton(b);
        b.Click += (_, _) => fn();
        return b;
    }

    bool _busy;
    async void LoadLevel(string path)
    {
        if (_busy) return;
        _busy = true;
        ShowOverlay("Loading " + Path.GetFileName(path) + "…");
        ModelCache.SetLevel(path);
        _vp.ResetGpu();
        _objs = new();            // viewport is hidden during load; keep it empty as a safety net
        _selected = null; _vp.Selected = null;

        Level lvl = null; List<Level.Obj> objs = null;
        try
        {
            await Task.Run(() =>
            {
                lvl = new Level(path);
                objs = lvl.Objects();
                // warm the (CPU-side) model + texture cache off the UI thread; GL upload stays on paint
                var models = objs.Select(o => Level.ModelOf(o.Data))
                                 .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
                for (int i = 0; i < models.Count; i++)
                {
                    ModelCache.Load(models[i]);
                    SetProgress(i + 1, models.Count);
                }
            });
        }
        catch (Exception ex)
        {
            HideOverlay(); _busy = false;
            MessageBox.Show(ex.ToString(), "Load failed");
            return;
        }

        _level = lvl; _objs = objs;
        _vp.FrameObjects(_objs);
        RefreshList();
        Text = "SM3DW Level Editor  -  " + Path.GetFileName(path);
        HideOverlay();
        _vp.Invalidate();
        _busy = false;
    }

    void ShowOverlay(string msg)
    {
        _overlayLbl.Text = msg;
        _overlayBar.Style = ProgressBarStyle.Marquee;
        _vp.Visible = false;
        _overlay.Visible = true;
        _overlay.BringToFront();
        _overlay.Refresh();
    }

    void SetProgress(int done, int total)
    {
        if (!IsHandleCreated) return;
        BeginInvoke(() =>
        {
            _overlayBar.Style = ProgressBarStyle.Continuous;
            _overlayBar.Maximum = Math.Max(total, 1);
            _overlayBar.Value = Math.Min(done, total);
            _overlayLbl.Text = $"Loading models…  {done}/{total}";
        });
    }

    void HideOverlay()
    {
        _overlay.Visible = false;
        _vp.Visible = true;
    }

    void RefreshList()
    {
        _list.BeginUpdate(); _list.Items.Clear();
        foreach (var o in _objs)
            _list.Items.Add($"{(o.Data.TryGetValue("Id", out var id) ? id : "?")}  {Level.ModelOf(o.Data)}");
        _list.EndUpdate();
    }

    bool _loading;
    void OnRow(int row)
    {
        if (row < 0 || row >= _objs.Count) return;
        var o = _objs[row];
        _selected = o; _vp.Selected = o;
        _loading = true;
        _idLbl.Text = o.Data.TryGetValue("Id", out var id) ? id?.ToString() : "-";
        _modelLbl.Text = Level.ModelOf(o.Data);
        foreach (var ((grp, ax), sb) in _spins)
            sb.Value = (decimal)Math.Clamp(Level.V(o.Data, grp, ax), -1e7f, 1e7f);
        _loading = false;
        _vp.Invalidate();
    }

    void OnEdit((string grp, string ax) key)
    {
        if (_loading || _selected is null) return;
        Level.SetV(_selected.Value.Data, key.grp, key.ax, (float)_spins[key].Value);
        _vp.Invalidate();
    }

    // refresh the Properties spinboxes from a live-dragged object (gizmo)
    void ReloadSpins(Dict d)
    {
        _loading = true;
        foreach (var ((grp, ax), sb) in _spins)
            sb.Value = (decimal)Math.Clamp(Level.V(d, grp, ax), -1e7f, 1e7f);
        _loading = false;
    }

    void Duplicate()
    {
        if (_selected is null || _level is null) return;
        var sel = _selected.Value;
        var clone = DeepClone(sel.Data);
        if (clone.TryGetValue("Translate", out var t) && t is Dict td)
            td["X"] = Convert.ToSingle(td["X"]) + 200f;
        ((List<object>)_level.Tree[sel.List]).Add(clone);
        _objs = _level.Objects(); _vp.FrameObjects(_objs); RefreshList();
    }

    void DeleteSel()
    {
        if (_selected is null || _level is null) return;
        var sel = _selected.Value;
        ((List<object>)_level.Tree[sel.List]).RemoveAll(x => ReferenceEquals(x, sel.Data));
        _selected = null; _vp.Selected = null;
        _objs = _level.Objects(); _vp.FrameObjects(_objs); RefreshList();
    }

    void SaveLevel()
    {
        if (_level is null) return;
        try
        {
            _level.Save();
            MessageBox.Show($"Wrote {Path.GetFileName(_level.Path)}\nBackup: .szs.bak", "Saved");
        }
        catch (Exception ex) { MessageBox.Show(ex.ToString(), "Save failed"); }
    }

    void OpenDialog()
    {
        using var ofd = new OpenFileDialog { Filter = "SZS (*.szs)|*.szs", InitialDirectory = Program.RomfsStage };
        if (ofd.ShowDialog() == DialogResult.OK) LoadLevel(ofd.FileName);
    }

    static Dict DeepClone(Dict d)
    {
        var r = new Dict();
        foreach (var kv in d) r[kv.Key] = kv.Value switch
        {
            Dict dd => DeepClone(dd),
            List<object> ll => ll.Select(x => x is Dict xd ? DeepClone(xd) : x).ToList<object>(),
            _ => kv.Value
        };
        return r;
    }
}

// ---------------------------------------------------------------- 3D viewport
public sealed class Viewport : Control
{
    public event Action<Level.Obj> Picked;
    public Level.Obj? Selected;

    List<Level.Obj> _objs = new();
    readonly List<(Level.Obj obj, float sx, float sy)> _cache = new();

    // orbit camera
    Vector3 _target = Vector3.Zero;
    float _yaw = 0.7f, _pitch = 0.6f, _dist = 3000f;
    Point _last; MouseButtons _btn;
    SoftRaster _raster; int _rw = -1, _rh = -1;

    static Matrix4x4 WorldOf(Dict d)
    {
        const float D2R = MathF.PI / 180f;
        var s = new Vector3(Level.V(d, "Scale", "X"), Level.V(d, "Scale", "Y"), Level.V(d, "Scale", "Z"));
        if (s == Vector3.Zero) s = Vector3.One;
        var r = new Vector3(Level.V(d, "Rotate", "X"), Level.V(d, "Rotate", "Y"), Level.V(d, "Rotate", "Z"));
        var t = new Vector3(Level.V(d, "Translate", "X"), Level.V(d, "Translate", "Y"), Level.V(d, "Translate", "Z"));
        return Matrix4x4.CreateScale(s)
             * Matrix4x4.CreateRotationX(r.X * D2R)
             * Matrix4x4.CreateRotationY(r.Y * D2R)
             * Matrix4x4.CreateRotationZ(r.Z * D2R)
             * Matrix4x4.CreateTranslation(t);
    }

    public Viewport()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(28, 30, 36);
    }

    public void SetObjects(List<Level.Obj> objs)
    {
        _objs = objs;
        if (objs.Count > 0)
        {
            var pts = objs.Select(o => new Vector3(Level.V(o.Data, "Translate", "X"),
                                                   Level.V(o.Data, "Translate", "Y"),
                                                   Level.V(o.Data, "Translate", "Z"))).ToList();
            var mean = Vector3.Zero; foreach (var p in pts) mean += p; mean /= pts.Count;
            _target = mean;
            var min = pts.Aggregate(Vector3.Min); var max = pts.Aggregate(Vector3.Max);
            _dist = Math.Max((max - min).Length() * 1.1f, 500f);
        }
        Invalidate();
    }

    Vector3 Eye()
    {
        float cp = MathF.Cos(_pitch);
        return _target + _dist * new Vector3(cp * MathF.Sin(_yaw), MathF.Sin(_pitch), cp * MathF.Cos(_yaw));
    }

    Matrix4x4 Mvp()
    {
        var view = Matrix4x4.CreateLookAt(Eye(), _target, Vector3.UnitY);
        float aspect = (float)Width / Math.Max(Height, 1);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, aspect, 1f, 1e7f);
        return view * proj;
    }

    bool Project(Matrix4x4 m, Vector3 p, out float sx, out float sy, out float depth)
    {
        var v = Vector4.Transform(new Vector4(p, 1f), m);
        sx = sy = depth = 0;
        if (v.W <= 1e-4f) return false;
        sx = (v.X / v.W * 0.5f + 0.5f) * Width;
        sy = (1 - (v.Y / v.W * 0.5f + 0.5f)) * Height;
        depth = v.W;
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        var m = Mvp();

        // ground grid
        using (var pen = new Pen(Color.FromArgb(55, 58, 66)))
        {
            const int step = 500;
            for (int i = -10; i <= 10; i++)
            {
                DrawSeg(g, pen, m, new Vector3(i * step + _target.X, 0, -10 * step + _target.Z),
                                    new Vector3(i * step + _target.X, 0, 10 * step + _target.Z));
                DrawSeg(g, pen, m, new Vector3(-10 * step + _target.X, 0, i * step + _target.Z),
                                    new Vector3(10 * step + _target.X, 0, i * step + _target.Z));
            }
        }

        // ---- real meshes (software rasterized) ----
        if (_raster == null) _raster = new SoftRaster();
        if (_rw != Width || _rh != Height) { _raster.Resize(Width, Height); _rw = Width; _rh = Height; }
        _raster.Clear();
        bool anyMesh = false;
        foreach (var o in _objs)
        {
            string model = Level.ModelOf(o.Data);
            var meshes = ModelCache.Get(model);
            if (meshes == null) continue;
            var world = WorldOf(o.Data);
            var tint = CategoryColor(model);
            foreach (var mesh in meshes) _raster.DrawMesh(mesh, world, m, tint);
            anyMesh = true;
        }
        if (anyMesh) _raster.Blit(g);

        // ---- projected centers: picking cache + boxes for model-less objects + selection ----
        var rows = new List<(float depth, float sx, float sy, Level.Obj obj)>();
        foreach (var o in _objs)
        {
            var p = new Vector3(Level.V(o.Data, "Translate", "X"), Level.V(o.Data, "Translate", "Y"), Level.V(o.Data, "Translate", "Z"));
            if (Project(m, p, out var sx, out var sy, out var d)) rows.Add((d, sx, sy, o));
        }
        rows.Sort((a, b) => b.depth.CompareTo(a.depth));

        _cache.Clear();
        foreach (var (depth, sx, sy, o) in rows)
        {
            string model = Level.ModelOf(o.Data);
            bool hasMesh = ModelCache.Get(model) != null;
            var col = CategoryColor(model);
            float scl = Math.Abs(Level.V(o.Data, "Scale", "X")) + Math.Abs(Level.V(o.Data, "Scale", "Z")) + 1;
            float r = Math.Clamp(1400f / depth * scl, 4, 26);
            bool sel = Selected.HasValue && ReferenceEquals(Selected.Value.Data, o.Data);
            if (!hasMesh)
            {
                using var brush = new SolidBrush(col);
                g.FillRectangle(brush, sx - r / 2, sy - r / 2, r, r);
                using var pen = new Pen(sel ? Color.White : ControlPaint.Dark(col), sel ? 3 : 1);
                g.DrawRectangle(pen, sx - r / 2, sy - r / 2, r, r);
            }
            else if (sel)
            {
                using var pen = new Pen(Color.White, 2);
                g.DrawRectangle(pen, sx - r, sy - r, r * 2, r * 2);
            }
            _cache.Add((o, sx, sy));
            if (sel)
                g.DrawString(model, Font, Brushes.White, sx + r + 2, sy - 6);
        }

        using var hud = new SolidBrush(Color.FromArgb(150, 150, 160));
        g.DrawString($"{_objs.Count} objects   |  L-drag orbit  R-drag pan  wheel zoom  click select",
                     Font, hud, 8, 6);
    }

    void DrawSeg(Graphics g, Pen pen, Matrix4x4 m, Vector3 a, Vector3 b)
    {
        if (Project(m, a, out var ax, out var ay, out _) && Project(m, b, out var bx, out var by, out _))
            g.DrawLine(pen, ax, ay, bx, by);
    }

    static Color CategoryColor(string model)
    {
        var m = (model ?? "").ToLowerInvariant();
        if (m.Contains("coin")) return Color.FromArgb(255, 210, 40);
        if (m.Contains("block")) return Color.FromArgb(200, 120, 60);
        if (m.Contains("course") || m.Contains("node")) return Color.FromArgb(90, 200, 255);
        if (m.Contains("miniature")) return Color.FromArgb(180, 130, 255);
        if (m.Contains("player") || m.Contains("mario")) return Color.FromArgb(255, 70, 70);
        if (m.Contains("bird") || m.Contains("butterfly") || m.Contains("effect")) return Color.FromArgb(120, 255, 150);
        if (m.Contains("area")) return Color.FromArgb(80, 220, 160);
        return Color.FromArgb(200, 200, 210);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _last = e.Location; _btn = e.Button;
        if (e.Button == MouseButtons.Left)
        {
            float best = 16 * 16; Level.Obj? hit = null;
            foreach (var (obj, sx, sy) in _cache)
            {
                float d = (sx - e.X) * (sx - e.X) + (sy - e.Y) * (sy - e.Y);
                if (d < best) { best = d; hit = obj; }
            }
            if (hit.HasValue) { Selected = hit; Picked?.Invoke(hit.Value); Invalidate(); }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_btn == MouseButtons.None) return;
        float dx = e.X - _last.X, dy = e.Y - _last.Y; _last = e.Location;
        if (_btn == MouseButtons.Left)
        {
            _yaw -= dx * 0.01f;
            _pitch = Math.Clamp(_pitch + dy * 0.01f, -1.5f, 1.5f);
        }
        else if (_btn == MouseButtons.Right)
        {
            var eye = Eye(); var f = Vector3.Normalize(_target - eye);
            var s = Vector3.Normalize(Vector3.Cross(f, Vector3.UnitY));
            var u = Vector3.Cross(s, f);
            float k = _dist * 0.0015f;
            _target += -s * dx * k + u * dy * k;
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e) { _btn = MouseButtons.None; }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        _dist *= e.Delta > 0 ? 0.9f : 1.1f;
        _dist = Math.Clamp(_dist, 50f, 5e6f);
        Invalidate();
    }
}
