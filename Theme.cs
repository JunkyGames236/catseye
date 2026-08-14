using System.Windows.Forms;
using System.Drawing;

namespace Sm3dwEditor;

/// <summary>Dark editor theme: one palette + helpers to style WinForms controls consistently.</summary>
static class Theme
{
    public static readonly Color Bg0 = Color.FromArgb(26, 27, 32);   // window
    public static readonly Color Bg1 = Color.FromArgb(34, 36, 42);   // panels
    public static readonly Color Bg2 = Color.FromArgb(44, 46, 54);   // inputs / list
    public static readonly Color Line = Color.FromArgb(54, 57, 66);
    public static readonly Color Text = Color.FromArgb(226, 228, 234);
    public static readonly Color Dim = Color.FromArgb(150, 154, 164);
    public static readonly Color Accent = Color.FromArgb(246, 183, 58); // amber (CATSEYE)
    public static readonly Color AccentDim = Color.FromArgb(120, 92, 34);
    public static readonly Color Ink = Color.FromArgb(20, 20, 24);

    public static void StyleButton(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Line;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(56, 59, 68);
        b.FlatAppearance.MouseDownBackColor = AccentDim;
        b.BackColor = Bg2;
        b.ForeColor = Text;
        b.Padding = new Padding(10, 5, 10, 5);
        b.Margin = new Padding(4);
        b.Cursor = Cursors.Hand;
        b.UseVisualStyleBackColor = false;
    }

    public static void StyleInput(Control c)
    {
        c.BackColor = Bg2;
        c.ForeColor = Text;
    }

    public sealed class DarkMenu : ToolStripProfessionalRenderer
    {
        public DarkMenu() : base(new Colors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        { e.TextColor = e.Item.Selected ? Ink : Text; base.OnRenderItemText(e); }

        sealed class Colors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Bg1;
            public override Color MenuStripGradientBegin => Bg0;
            public override Color MenuStripGradientEnd => Bg0;
            public override Color MenuItemSelected => Accent;
            public override Color MenuItemSelectedGradientBegin => Accent;
            public override Color MenuItemSelectedGradientEnd => Accent;
            public override Color MenuItemPressedGradientBegin => Bg1;
            public override Color MenuItemPressedGradientEnd => Bg1;
            public override Color MenuItemBorder => Accent;
            public override Color MenuBorder => Line;
            public override Color ImageMarginGradientBegin => Bg1;
            public override Color ImageMarginGradientMiddle => Bg1;
            public override Color ImageMarginGradientEnd => Bg1;
            public override Color SeparatorDark => Line;
            public override Color SeparatorLight => Line;
            public override Color CheckBackground => AccentDim;
            public override Color CheckSelectedBackground => Accent;
        }
    }
}
