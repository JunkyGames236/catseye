using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using System.Windows.Forms;
using WinColor = System.Drawing.Color;

namespace Sm3dwEditor;

using Dict = System.Collections.Generic.Dictionary<string, object>;

/// <summary>GPU viewport (OpenTK GLControl). Uploads BFRES meshes to VBOs once, draws all objects.</summary>
public sealed class GlViewport : OpenTK.GLControl.GLControl
{
    public event Action<Level.Obj> Picked;
    public event Action TransformChanged;      // fired while dragging the gizmo (refresh Properties)
    public Level.Obj? Selected;
    public Func<List<Level.Obj>> ObjectsProvider;

    // translate gizmo
    int _gizmoVao, _gizmoVbo; bool _gizmoReady;
    int _dragAxis = -1;                        // 0=X 1=Y 2=Z while dragging, else -1
    public float SnapStep = 100f;              // grid increment when snapping (hold Ctrl/Alt)
    static readonly Vector3[] Axes = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };

    // ---- user-toggleable view options (Options menu) ----
    public bool CullBackfaces = true;
    public bool Wireframe = false;
    public bool PlayAnimation = true;
    public bool ShowTextures = true;
    public bool ShowSky = false;               // the giant sky dome (SkyBlueA/SkyInsideCold) — hidden by default

    static bool IsSky(string m) => m != null && m.StartsWith("Sky", StringComparison.OrdinalIgnoreCase);

    Vector3 _target = Vector3.Zero;
    float _yaw = 0.7f, _pitch = 0.6f, _dist = 3000f;
    System.Drawing.Point _last; MouseButtons _btn;
    Matrix4 _view, _proj;

    bool _glReady;
    int _prog, _uMvp, _uModel, _uTint, _uTex, _uHasTex, _uHasCol, _uPick, _uEye, _uGray;

    sealed class Gpu
    {
        public int Vao, Vbo, Count, Tex; public bool HasCol;
        public Bfres.Mesh Src;      // for per-frame skinning
        public float[] Buf;         // interleaved vertex buffer (stride 11), rewritten when animated
        public bool Anim;
        public bool Gray;           // albedo is grayscale (BC4) -> tint by category color
    }
    readonly Dictionary<string, List<Gpu>> _gpuCache = new();
    readonly List<(Level.Obj obj, float sx, float sy)> _pick = new();

    // animation clock (drives skeletal playback)
    readonly System.Windows.Forms.Timer _clock = new() { Interval = 33 };
    float _animTime;   // seconds
    const float Fps = 30f;

    readonly HashSet<Keys> _keys = new();      // held movement keys (WASD/QE/Space)

    public GlViewport()
    {
        Dock = DockStyle.Fill;
        TabStop = true;                        // needed to receive keyboard focus
        _clock.Tick += (_, _) => { _animTime += 0.033f; bool moved = FlyStep(); if (_hasAnim || moved) Invalidate(); };
        _clock.Start();
    }

    // WASD = move on the camera plane, Q/E (or Space/Shift) = down/up. Speed scales with zoom.
    protected override bool IsInputKey(Keys k) =>
        k is Keys.W or Keys.A or Keys.S or Keys.D or Keys.Q or Keys.E or Keys.Space or Keys.ShiftKey || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e) { _keys.Add(e.KeyCode); base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { _keys.Remove(e.KeyCode); base.OnKeyUp(e); }

    bool FlyStep()
    {
        if (_keys.Count == 0) return false;
        var eye = Eye();
        var fwd = Vector3.Normalize(_target - eye);
        var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
        var mv = Vector3.Zero;
        if (_keys.Contains(Keys.W)) mv += fwd;
        if (_keys.Contains(Keys.S)) mv -= fwd;
        if (_keys.Contains(Keys.D)) mv += right;
        if (_keys.Contains(Keys.A)) mv -= right;
        if (_keys.Contains(Keys.E) || _keys.Contains(Keys.Space)) mv += Vector3.UnitY;
        if (_keys.Contains(Keys.Q) || _keys.Contains(Keys.ShiftKey)) mv -= Vector3.UnitY;
        if (mv.LengthSquared < 1e-6f) return false;
        _target += Vector3.Normalize(mv) * (_dist * 0.02f);
        return true;
    }

    bool _hasAnim;     // any animated model in the current scene (set during paint)

    // ---------- GL init ----------
    void EnsureGl()
    {
        if (_glReady) return;
        MakeCurrent();
        GL.Enable(EnableCap.DepthTest);
        GL.Enable(EnableCap.CullFace); GL.CullFace(CullFaceMode.Back);
        GL.ClearColor(0.11f, 0.12f, 0.14f, 1f);

        string vs = @"#version 330 core
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aNormal;
layout(location=2) in vec2 aUv;
layout(location=3) in vec3 aColor;
uniform mat4 uMvp; uniform mat4 uModel;
out vec3 vN; out vec2 vUv; out vec3 vColor; out vec3 vWorld;
void main(){
  gl_Position = vec4(aPos,1.0)*uMvp;
  vN = (vec4(aNormal,0.0)*uModel).xyz;
  vWorld = (vec4(aPos,1.0)*uModel).xyz;
  vUv = aUv; vColor = aColor;
}";
        // SM3DW-style shading (original): albedo * baked vertex-color AO, half-Lambert diffuse,
        // cool ambient fill, and a soft rim/fresnel for the vinyl-toy edge pop.
        string fs = @"#version 330 core
in vec3 vN; in vec2 vUv; in vec3 vColor; in vec3 vWorld; out vec4 frag;
uniform vec3 uTint; uniform sampler2D uTex; uniform int uHasTex; uniform int uHasCol; uniform int uPick; uniform int uGray;
uniform vec3 uEye;
void main(){
  if (uPick==1){ frag = vec4(uTint,1.0); return; }   // flat ID color for GPU picking
  vec3 N = normalize(vN);
  vec3 V = normalize(uEye - vWorld);
  vec3 L = normalize(vec3(0.35,0.9,0.45));

  vec3 albedo = uHasTex==1 ? texture(uTex, vUv).rgb : (uHasCol==1 ? vColor : uTint);
  if (uHasTex==1 && uGray==1) albedo *= uTint;        // grayscale (BC4) albedo -> tint (e.g. gold coin)
  else if (uHasTex==1 && uHasCol==1) albedo *= vColor; // baked AO/shading tint (the SM3DW trait)

  float hl = dot(N, L) * 0.5 + 0.5;                  // half-Lambert
  hl *= hl;
  vec3 ambient = vec3(0.33, 0.35, 0.40);             // cool, non-black fill
  vec3 keyCol  = vec3(0.70, 0.67, 0.60);             // warm key (ambient+key peaks ~1.0)
  float rim = pow(1.0 - max(dot(N, V), 0.0), 3.5) * 0.12;

  vec3 col = albedo * (ambient + hl * keyCol) + rim;
  frag = vec4(col, 1.0);
}";
        int v = Compile(ShaderType.VertexShader, vs);
        int f = Compile(ShaderType.FragmentShader, fs);
        _prog = GL.CreateProgram();
        GL.AttachShader(_prog, v); GL.AttachShader(_prog, f);
        GL.LinkProgram(_prog);
        GL.GetProgram(_prog, GetProgramParameterName.LinkStatus, out int ok);
        if (ok == 0) throw new Exception("link: " + GL.GetProgramInfoLog(_prog));
        GL.DeleteShader(v); GL.DeleteShader(f);
        _uMvp = GL.GetUniformLocation(_prog, "uMvp");
        _uModel = GL.GetUniformLocation(_prog, "uModel");
        _uTint = GL.GetUniformLocation(_prog, "uTint");
        _uTex = GL.GetUniformLocation(_prog, "uTex");
        _uHasTex = GL.GetUniformLocation(_prog, "uHasTex");
        _uHasCol = GL.GetUniformLocation(_prog, "uHasCol");
        _uPick = GL.GetUniformLocation(_prog, "uPick");
        _uEye = GL.GetUniformLocation(_prog, "uEye");
        _uGray = GL.GetUniformLocation(_prog, "uGray");
        _glReady = true;
    }

    static int Compile(ShaderType t, string src)
    {
        int s = GL.CreateShader(t);
        GL.ShaderSource(s, src); GL.CompileShader(s);
        GL.GetShader(s, ShaderParameter.CompileStatus, out int ok);
        if (ok == 0) throw new Exception(t + ": " + GL.GetShaderInfoLog(s));
        return s;
    }

    /// <summary>Drop all uploaded VAOs/textures (call on level switch so GPU state doesn't leak
    /// or show stale textures from the previous level).</summary>
    public void ResetGpu()
    {
        if (_glReady)
        {
            MakeCurrent();
            var deletedTex = new HashSet<int>();
            foreach (var list in _gpuCache.Values)
            {
                if (list == null) continue;
                foreach (var g in list)
                {
                    if (g.Vao != 0) GL.DeleteVertexArray(g.Vao);
                    if (g.Vbo != 0) GL.DeleteBuffer(g.Vbo);
                    if (g.Tex != 0 && deletedTex.Add(g.Tex)) GL.DeleteTexture(g.Tex);
                }
            }
        }
        _gpuCache.Clear();
    }

    List<Gpu> GetGpu(string model)
    {
        if (_gpuCache.TryGetValue(model, out var g)) return g;
        List<Gpu> built = null;
        var mdl = ModelCache.Load(model);
        if (mdl != null)
        {
            // dedupe GL textures by name AND wrap mode — the same texture can be sampled with
            // different wrap by different materials (e.g. SuperBell's ball=repeat, body=mirror).
            var texIds = new Dictionary<string, int>();
            built = new List<Gpu>();
            foreach (var m in mdl.Meshes)
            {
                int tex = 0; bool gray = false;
                if (!string.IsNullOrEmpty(m.AlbedoTex))
                {
                    mdl.Textures.TryGetValue(m.AlbedoTex, out var bt);
                    gray = bt != null && bt.Gray;
                    string tkey = $"{m.AlbedoTex}|{m.WrapU}|{m.WrapV}";
                    if (!texIds.TryGetValue(tkey, out tex))
                    {
                        tex = bt != null ? UploadTexture(bt, m.WrapU, m.WrapV) : 0;
                        texIds[tkey] = tex;
                    }
                }
                int nv = m.Positions.Length / 3;
                if (nv == 0 || m.Indices.Length == 0) continue;
                var normals = (m.Normals.Length == nv * 3) ? m.Normals : ComputeNormals(m);
                bool hasUv = m.Uvs.Length == nv * 2;
                bool hasCol = m.Colors.Length == nv * 3;
                bool anim = m.Animatable && mdl.CanAnimate;
                // interleave pos(3)+normal(3)+uv(2)+color(3) = 11 floats
                var buf = new float[nv * 11];
                for (int i = 0; i < nv; i++)
                {
                    buf[i*11+0] = m.Positions[i*3+0]; buf[i*11+1] = m.Positions[i*3+1]; buf[i*11+2] = m.Positions[i*3+2];
                    buf[i*11+3] = normals[i*3+0];     buf[i*11+4] = normals[i*3+1];     buf[i*11+5] = normals[i*3+2];
                    buf[i*11+6] = hasUv ? m.Uvs[i*2+0] : 0f; buf[i*11+7] = hasUv ? m.Uvs[i*2+1] : 0f;
                    buf[i*11+8] = hasCol ? m.Colors[i*3+0] : 1f; buf[i*11+9] = hasCol ? m.Colors[i*3+1] : 1f; buf[i*11+10] = hasCol ? m.Colors[i*3+2] : 1f;
                }
                int vao = GL.GenVertexArray(); GL.BindVertexArray(vao);
                int vbo = GL.GenBuffer(); GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                GL.BufferData(BufferTarget.ArrayBuffer, buf.Length * 4, buf, anim ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                int ebo = GL.GenBuffer(); GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                GL.BufferData(BufferTarget.ElementArrayBuffer, m.Indices.Length * 4, m.Indices, BufferUsageHint.StaticDraw);
                int st = 11 * 4;
                GL.EnableVertexAttribArray(0); GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, st, 0);
                GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, st, 3 * 4);
                GL.EnableVertexAttribArray(2); GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, st, 6 * 4);
                GL.EnableVertexAttribArray(3); GL.VertexAttribPointer(3, 3, VertexAttribPointerType.Float, false, st, 8 * 4);
                GL.BindVertexArray(0);
                built.Add(new Gpu { Vao = vao, Vbo = vbo, Count = m.Indices.Length, Tex = tex, HasCol = hasCol,
                                    Src = anim ? m : null, Buf = anim ? buf : null, Anim = anim, Gray = gray });
            }
        }
        _gpuCache[model] = built;
        return built;
    }

    static TextureWrapMode GlWrap(int m) => m switch
    {
        1 => TextureWrapMode.MirroredRepeat,
        2 => TextureWrapMode.ClampToEdge,
        3 => TextureWrapMode.ClampToEdge, // mirror-clamp -> closest supported
        _ => TextureWrapMode.Repeat,
    };

    static int UploadTexture(Bntx.Tex t, int wrapU = 0, int wrapV = 0)
    {
        int id = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, id);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, t.W, t.H, 0,
                      PixelFormat.Rgba, PixelType.UnsignedByte, t.Rgba);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GlWrap(wrapU));
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GlWrap(wrapV));
        GL.BindTexture(TextureTarget.Texture2D, 0);
        return id;
    }

    static float[] ComputeNormals(Bfres.Mesh m)
    {
        int nv = m.Positions.Length / 3;
        var n = new float[nv * 3];
        var idx = m.Indices;
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = idx[t], b = idx[t+1], c = idx[t+2];
            if (a >= nv || b >= nv || c >= nv) continue;
            var pa = new Vector3(m.Positions[a*3], m.Positions[a*3+1], m.Positions[a*3+2]);
            var pb = new Vector3(m.Positions[b*3], m.Positions[b*3+1], m.Positions[b*3+2]);
            var pc = new Vector3(m.Positions[c*3], m.Positions[c*3+1], m.Positions[c*3+2]);
            var fn = Vector3.Cross(pb - pa, pc - pa);
            foreach (int k in new[] { a, b, c }) { n[k*3]+=fn.X; n[k*3+1]+=fn.Y; n[k*3+2]+=fn.Z; }
        }
        return n;
    }

    // ---------- skeletal animation ----------
    // Pick a sensible looping idle clip.
    static Fska.Clip DefaultClip(List<Fska.Clip> clips)
    {
        foreach (var pref in new[] { "Wait", "WaitA", "Wait01", "Stand", "Idle", "Walk" })
        {
            var c = clips.Find(x => x.Name == pref);
            if (c != null && c.FrameCount > 0) return c;
        }
        var w = clips.Find(x => x.Name.Contains("Wait") && x.FrameCount > 0);
        return w ?? clips.Find(x => x.FrameCount > 0);
    }

    // Evaluate a clip -> per-bone skinning palette (invBind * animatedWorld).
    static System.Numerics.Matrix4x4[] BuildPalette(ModelCache.Model mdl, Fska.Clip clip, float frame)
    {
        var sk = mdl.Skel; int nb = sk.Names.Length;
        var local = (System.Numerics.Matrix4x4[])sk.BindLocal.Clone();
        var animLocals = Fska.Evaluate(mdl.Bytes, clip, frame);
        for (int i = 0; i < nb; i++)
            if (animLocals.TryGetValue(sk.Names[i], out var m)) local[i] = m;

        var world = new System.Numerics.Matrix4x4[nb];
        var done = new bool[nb];
        System.Numerics.Matrix4x4 W(int i)
        {
            if (done[i]) return world[i];
            done[i] = true;
            int p = sk.Parent[i];
            world[i] = (p < 0 || p >= nb || p == i) ? local[i] : local[i] * W(p);
            return world[i];
        }
        var pal = new System.Numerics.Matrix4x4[nb];
        for (int i = 0; i < nb; i++) { W(i); pal[i] = sk.InvBind[i] * world[i]; }
        return pal;
    }

    void Animate(ModelCache.Model mdl, List<Gpu> gpu)
    {
        var clip = DefaultClip(mdl.Clips);
        if (clip == null || clip.FrameCount <= 0) return;
        float frame = (_animTime * Fps) % clip.FrameCount;
        var pal = BuildPalette(mdl, clip, frame);

        foreach (var g in gpu)
        {
            if (!g.Anim || g.Src == null) continue;
            var m = g.Src; int nv = m.Positions.Length / 3;
            bool hasN = m.Normals.Length == nv * 3;
            for (int i = 0; i < nv; i++)
            {
                var bp = new System.Numerics.Vector3(m.Positions[i*3], m.Positions[i*3+1], m.Positions[i*3+2]);
                var bn = hasN ? new System.Numerics.Vector3(m.Normals[i*3], m.Normals[i*3+1], m.Normals[i*3+2]) : default;
                var acc = System.Numerics.Vector3.Zero; var accN = System.Numerics.Vector3.Zero;
                for (int k = 0; k < 4; k++)
                {
                    float w = m.SkinWeights[i*4+k]; if (w <= 0f) continue;
                    int bi = m.SkinBones[i*4+k]; if (bi < 0 || bi >= pal.Length) continue;
                    acc += System.Numerics.Vector3.Transform(bp, pal[bi]) * w;
                    if (hasN) accN += System.Numerics.Vector3.TransformNormal(bn, pal[bi]) * w;
                }
                g.Buf[i*11+0] = acc.X; g.Buf[i*11+1] = acc.Y; g.Buf[i*11+2] = acc.Z;
                if (hasN) { g.Buf[i*11+3] = accN.X; g.Buf[i*11+4] = accN.Y; g.Buf[i*11+5] = accN.Z; }
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, g.Vbo);
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, g.Buf.Length * 4, g.Buf);
        }
    }

    // ---------- camera ----------
    Vector3 Eye()
    {
        float cp = MathF.Cos(_pitch);
        return _target + _dist * new Vector3(cp * MathF.Sin(_yaw), MathF.Sin(_pitch), cp * MathF.Cos(_yaw));
    }

    static Matrix4 WorldOf(Dict d)
    {
        const float D2R = MathF.PI / 180f;
        float sx = Level.V(d,"Scale","X"), sy = Level.V(d,"Scale","Y"), sz = Level.V(d,"Scale","Z");
        if (sx==0 && sy==0 && sz==0){ sx=sy=sz=1; }
        var t = new Vector3(Level.V(d,"Translate","X"), Level.V(d,"Translate","Y"), Level.V(d,"Translate","Z"));
        return Matrix4.CreateScale(sx,sy,sz)
             * Matrix4.CreateRotationX(Level.V(d,"Rotate","X")*D2R)
             * Matrix4.CreateRotationY(Level.V(d,"Rotate","Y")*D2R)
             * Matrix4.CreateRotationZ(Level.V(d,"Rotate","Z")*D2R)
             * Matrix4.CreateTranslation(t);
    }

    public void FrameObjects(List<Level.Obj> objs)
    {
        if (objs == null || objs.Count == 0) return;
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue); var mean = Vector3.Zero;
        foreach (var o in objs)
        {
            var p = new Vector3(Level.V(o.Data,"Translate","X"), Level.V(o.Data,"Translate","Y"), Level.V(o.Data,"Translate","Z"));
            min = Vector3.ComponentMin(min, p); max = Vector3.ComponentMax(max, p); mean += p;
        }
        _target = mean / objs.Count;
        _dist = MathF.Max((max - min).Length * 1.1f, 500f);
        Invalidate();
    }

    Matrix4 ViewProj()
    {
        float aspect = (float)Width / Math.Max(Height, 1);
        _view = Matrix4.LookAt(Eye(), _target, Vector3.UnitY);
        _proj = Matrix4.CreatePerspectiveFieldOfView(MathF.PI / 3f, aspect, 1f, 1e7f);
        return _view * _proj;
    }

    /// <summary>GPU color-pick: render every meshed object with a unique flat ID color into the
    /// back buffer, read the pixel under the cursor, decode the object index. Pixel-perfect on the
    /// real (animated) silhouette and depth-correct — no swap, so the user never sees the ID colors.</summary>
    Level.Obj? PickAt(int mx, int my)
    {
        if (!_glReady) return null;
        var objs = ObjectsProvider?.Invoke();
        if (objs == null || objs.Count == 0) return null;
        MakeCurrent();
        GL.Viewport(0, 0, Width, Height);
        GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Fill);
        GL.Disable(EnableCap.Dither);
        GL.Disable(EnableCap.CullFace);          // pick against both sides
        GL.ClearColor(1f, 1f, 1f, 1f);           // 0xFFFFFF = "no object"
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        GL.UseProgram(_prog);
        GL.Uniform1(_uPick, 1);
        var vp = ViewProj();
        for (int i = 0; i < objs.Count; i++)
        {
            string model = Level.ModelOf(objs[i].Data);
            if (!ShowSky && IsSky(model)) continue;
            var gpu = GetGpu(model);
            if (gpu == null || gpu.Count == 0) continue;
            var world = WorldOf(objs[i].Data);
            var mvp = world * vp;
            GL.UniformMatrix4(_uMvp, true, ref mvp);
            GL.Uniform3(_uTint, (i & 0xFF) / 255f, ((i >> 8) & 0xFF) / 255f, ((i >> 16) & 0xFF) / 255f);
            foreach (var g in gpu) { GL.BindVertexArray(g.Vao); GL.DrawElements(PrimitiveType.Triangles, g.Count, DrawElementsType.UnsignedInt, 0); }
        }
        var px = new byte[4];
        GL.ReadPixels(mx, Height - my - 1, 1, 1, PixelFormat.Rgba, PixelType.UnsignedByte, px);
        GL.ClearColor(0.11f, 0.12f, 0.14f, 1f);
        Invalidate();                            // redraw the normal (non-pick) view
        int id = px[0] | (px[1] << 8) | (px[2] << 16);
        return (id >= 0 && id < objs.Count) ? objs[id] : (Level.Obj?)null;
    }

    // ---------- translate gizmo ----------
    Vector3 SelPos() => Selected.HasValue
        ? new Vector3(Level.V(Selected.Value.Data,"Translate","X"), Level.V(Selected.Value.Data,"Translate","Y"), Level.V(Selected.Value.Data,"Translate","Z"))
        : Vector3.Zero;

    float GizmoLen() => _dist * 0.16f;          // world length → ~constant on-screen size

    bool ProjectPt(Matrix4 vp, Vector3 p, out float sx, out float sy)
    {
        var c = new Vector4(p, 1f) * vp;
        sx = sy = 0;
        if (c.W <= 1e-4f) return false;
        sx = (c.X / c.W * 0.5f + 0.5f) * Width;
        sy = (1 - (c.Y / c.W * 0.5f + 0.5f)) * Height;
        return true;
    }

    static float DistToSeg(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx-ax, dy = by-ay; float len2 = dx*dx+dy*dy;
        float t = len2 < 1e-6f ? 0 : Math.Clamp(((px-ax)*dx+(py-ay)*dy)/len2, 0f, 1f);
        float cx = ax+dx*t, cy = ay+dy*t;
        return MathF.Sqrt((px-cx)*(px-cx)+(py-cy)*(py-cy));
    }

    // which axis handle is under (mx,my)? -1 = none.
    int PickAxis(int mx, int my)
    {
        if (!Selected.HasValue) return -1;
        var vp = ViewProj(); var P = SelPos(); float len = GizmoLen();
        if (!ProjectPt(vp, P, out float sx0, out float sy0)) return -1;
        int best = -1; float bestD = 9f;
        for (int a = 0; a < 3; a++)
            if (ProjectPt(vp, P + Axes[a]*len, out float sx1, out float sy1))
            {
                float d = DistToSeg(mx, my, sx0, sy0, sx1, sy1);
                if (d < bestD) { bestD = d; best = a; }
            }
        return best;
    }

    const int ConeSeg = 10;                    // cone base segments
    const int ConeTris = ConeSeg * 2;          // side fan + base fan

    // 3 axis shafts (lines, 0->0.8) + a cone arrowhead per axis (tip at 1.0). Unit space.
    static float[] BuildGizmoGeo()
    {
        var verts = new List<float>();
        void V(Vector3 p) { verts.Add(p.X); verts.Add(p.Y); verts.Add(p.Z); }
        Vector3[] dirs = { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };
        // shaft lines first (2 verts each)
        foreach (var d in dirs) { V(Vector3.Zero); V(d * 0.8f); }
        // cones
        const float baseAt = 0.78f, tipAt = 1.0f, r = 0.06f;
        foreach (var d in dirs)
        {
            var u = new Vector3(d.Y, d.Z, d.X);          // any perpendicular
            var w = Vector3.Cross(d, u);
            var tip = d * tipAt; var center = d * baseAt;
            for (int i = 0; i < ConeSeg; i++)
            {
                float a0 = MathF.Tau * i / ConeSeg, a1 = MathF.Tau * (i + 1) / ConeSeg;
                var p0 = center + (u * MathF.Cos(a0) + w * MathF.Sin(a0)) * r;
                var p1 = center + (u * MathF.Cos(a1) + w * MathF.Sin(a1)) * r;
                V(tip); V(p0); V(p1);                    // side
                V(center); V(p1); V(p0);                 // base cap
            }
        }
        return verts.ToArray();
    }

    void DrawGizmo(Matrix4 vp)
    {
        if (!Selected.HasValue) return;
        if (!_gizmoReady)
        {
            var g = BuildGizmoGeo();
            _gizmoVao = GL.GenVertexArray(); GL.BindVertexArray(_gizmoVao);
            _gizmoVbo = GL.GenBuffer(); GL.BindBuffer(BufferTarget.ArrayBuffer, _gizmoVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, g.Length*4, g, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0); GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3*4, 0);
            GL.BindVertexArray(0); _gizmoReady = true;
        }
        var P = SelPos(); float len = GizmoLen();
        var model = Matrix4.CreateScale(len) * Matrix4.CreateTranslation(P);
        var mvp = model * vp;
        GL.Disable(EnableCap.DepthTest);        // always on top
        GL.Disable(EnableCap.CullFace);         // cones are two-sided to the eye
        GL.LineWidth(3f);
        GL.UseProgram(_prog);
        GL.Uniform1(_uPick, 1);                 // flat unlit color path
        GL.UniformMatrix4(_uMvp, true, ref mvp);
        GL.BindVertexArray(_gizmoVao);
        var cols = new[] { new Vector3(1f,0.25f,0.25f), new Vector3(0.3f,1f,0.3f), new Vector3(0.35f,0.5f,1f) };
        // layout: 6 line verts (2/axis), then per-axis cone of ConeTris*3 verts
        for (int a = 0; a < 3; a++)
        {
            var c = _dragAxis == a ? new Vector3(1f,1f,0.4f) : cols[a];
            GL.Uniform3(_uTint, c.X, c.Y, c.Z);
            GL.DrawArrays(PrimitiveType.Lines, a*2, 2);
            GL.DrawArrays(PrimitiveType.Triangles, 6 + a*ConeTris*3, ConeTris*3);
        }
        GL.Uniform1(_uPick, 0);
        GL.Enable(EnableCap.DepthTest);
        if (CullBackfaces) GL.Enable(EnableCap.CullFace);
    }

    // ---------- render ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        try { EnsureGl(); } catch (Exception ex) { ShowError(e, ex); return; }
        MakeCurrent();
        GL.Viewport(0, 0, Width, Height);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        if (CullBackfaces) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
        GL.PolygonMode(MaterialFace.FrontAndBack, Wireframe ? PolygonMode.Line : PolygonMode.Fill);

        var vp = ViewProj();

        GL.UseProgram(_prog);
        GL.Uniform1(_uPick, 0);
        var eye = Eye();
        GL.Uniform3(_uEye, eye.X, eye.Y, eye.Z);
        var objs = ObjectsProvider?.Invoke();
        _pick.Clear();
        _hasAnim = false;
        if (objs != null)
        {
            foreach (var o in objs)
            {
                string model = Level.ModelOf(o.Data);
                if (!ShowSky && IsSky(model)) continue;   // skip the sky dome
                bool coinLike = model != null && model.ToLowerInvariant().Contains("coin");
                var gpu = GetGpu(model);
                var world = WorldOf(o.Data);
                var col = TintOf(model, Selected.HasValue && ReferenceEquals(Selected.Value.Data, o.Data));
                if (gpu != null && gpu.Count > 0)
                {
                    // skeletal animation: skin this model's animated meshes for the current frame
                    var mdl = ModelCache.Load(model);
                    if (mdl != null && mdl.CanAnimate && PlayAnimation)
                    {
                        _hasAnim = true;
                        Animate(mdl, gpu);
                    }

                    var mvp = world * vp;
                    GL.UniformMatrix4(_uMvp, true, ref mvp);
                    GL.UniformMatrix4(_uModel, true, ref world);
                    GL.Uniform3(_uTint, col.X, col.Y, col.Z);
                    GL.Uniform1(_uTex, 0);
                    bool isSel = Selected.HasValue && ReferenceEquals(Selected.Value.Data, o.Data);
                    foreach (var g in gpu)
                    {
                        bool tex = g.Tex != 0 && !isSel && ShowTextures;
                        GL.Uniform1(_uHasTex, tex ? 1 : 0);
                        GL.Uniform1(_uHasCol, (g.HasCol && !isSel) ? 1 : 0);
                        GL.Uniform1(_uGray, (tex && g.Gray && coinLike) ? 1 : 0);
                        if (tex) { GL.ActiveTexture(TextureUnit.Texture0); GL.BindTexture(TextureTarget.Texture2D, g.Tex); }
                        GL.BindVertexArray(g.Vao);
                        GL.DrawElements(PrimitiveType.Triangles, g.Count, DrawElementsType.UnsignedInt, 0);
                    }
                }
                // projected center for picking
                var c4 = new Vector4(new Vector3(Level.V(o.Data,"Translate","X"),Level.V(o.Data,"Translate","Y"),Level.V(o.Data,"Translate","Z")), 1f) * vp;
                if (c4.W > 1e-4f)
                    _pick.Add((o, (c4.X/c4.W*0.5f+0.5f)*Width, (1-(c4.Y/c4.W*0.5f+0.5f))*Height));
            }
        }
        GL.BindVertexArray(0);
        DrawGizmo(vp);
        SwapBuffers();
    }

    void ShowError(PaintEventArgs e, Exception ex)
    {
        e.Graphics.Clear(WinColor.FromArgb(40, 20, 20));
        e.Graphics.DrawString("GL init failed:\n" + ex.Message, Font, System.Drawing.Brushes.Salmon, 10, 10);
    }

    static Vector3 TintOf(string model, bool sel)
    {
        if (sel) return new Vector3(1f, 1f, 1f);
        var c = CategoryColor(model);
        return new Vector3(c.R / 255f, c.G / 255f, c.B / 255f);
    }

    static WinColor CategoryColor(string model)
    {
        var m = (model ?? "").ToLowerInvariant();
        if (m.Contains("coin")) return WinColor.FromArgb(255, 210, 40);
        if (m.Contains("block")) return WinColor.FromArgb(200, 120, 60);
        if (m.Contains("course") || m.Contains("node")) return WinColor.FromArgb(90, 200, 255);
        if (m.Contains("miniature")) return WinColor.FromArgb(180, 130, 255);
        if (m.Contains("player") || m.Contains("mario")) return WinColor.FromArgb(255, 70, 70);
        if (m.Contains("cloud")) return WinColor.FromArgb(235, 235, 245);
        return WinColor.FromArgb(190, 195, 205);
    }

    // ---------- interaction ----------
    protected override void OnMouseDown(MouseEventArgs e)
    {
        _last = e.Location; _btn = e.Button;
        Focus();                               // capture keyboard for WASD fly
        if (e.Button == MouseButtons.Left)
        {
            // grab a gizmo axis first (so dragging it moves the object, not the camera)
            _dragAxis = PickAxis(e.X, e.Y);
            if (_dragAxis >= 0) { Invalidate(); return; }

            // exact GPU pick on real geometry first; fall back to nearest projected center for
            // model-less objects (areas, nodes) that have no mesh to hit.
            var hit = PickAt(e.X, e.Y);
            if (!hit.HasValue)
            {
                float best = 18 * 18;
                foreach (var (obj, sx, sy) in _pick)
                {
                    float d = (sx-e.X)*(sx-e.X)+(sy-e.Y)*(sy-e.Y);
                    if (d < best) { best = d; hit = obj; }
                }
            }
            if (hit.HasValue) { Selected = hit; Picked?.Invoke(hit.Value); Invalidate(); }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_btn == MouseButtons.None) return;
        // dragging a gizmo axis: move the object along that world axis
        if (_dragAxis >= 0 && Selected.HasValue)
        {
            var vp = ViewProj(); var P = SelPos(); float len = GizmoLen();
            if (ProjectPt(vp, P, out float sx0, out float sy0) && ProjectPt(vp, P + Axes[_dragAxis]*len, out float sx1, out float sy1))
            {
                var sAxis = new Vector2(sx1-sx0, sy1-sy0); float al = sAxis.Length;
                if (al > 1e-3f)
                {
                    var md = new Vector2(e.X - _last.X, e.Y - _last.Y);
                    float movePix = Vector2.Dot(md, sAxis / al);
                    float moveWorld = movePix / al * len;
                    var np = P + Axes[_dragAxis] * moveWorld;
                    // snap the dragged axis to the grid while Ctrl (or Alt) is held
                    bool snap = (ModifierKeys & (Keys.Control | Keys.Alt)) != 0 && SnapStep > 0;
                    if (snap)
                    {
                        if (_dragAxis == 0) np.X = MathF.Round(np.X / SnapStep) * SnapStep;
                        else if (_dragAxis == 1) np.Y = MathF.Round(np.Y / SnapStep) * SnapStep;
                        else np.Z = MathF.Round(np.Z / SnapStep) * SnapStep;
                    }
                    Level.SetV(Selected.Value.Data, "Translate", "X", np.X);
                    Level.SetV(Selected.Value.Data, "Translate", "Y", np.Y);
                    Level.SetV(Selected.Value.Data, "Translate", "Z", np.Z);
                    TransformChanged?.Invoke();
                }
            }
            _last = e.Location; Invalidate(); return;
        }
        float dx = e.X - _last.X, dy = e.Y - _last.Y; _last = e.Location;
        if (_btn == MouseButtons.Left) { _yaw -= dx*0.01f; _pitch = Math.Clamp(_pitch + dy*0.01f, -1.5f, 1.5f); }
        else if (_btn == MouseButtons.Right)
        {
            var eye = Eye(); var f = Vector3.Normalize(_target - eye);
            var s = Vector3.Normalize(Vector3.Cross(f, Vector3.UnitY)); var u = Vector3.Cross(s, f);
            float k = _dist * 0.0015f; _target += -s*dx*k + u*dy*k;
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e) { _btn = MouseButtons.None; _dragAxis = -1; }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        _dist *= e.Delta > 0 ? 0.9f : 1.1f; _dist = Math.Clamp(_dist, 50f, 5e6f); Invalidate();
    }
}
