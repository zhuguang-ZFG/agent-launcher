#if INTEGRATION_TESTS
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private int CheckTerminalImeGeometry()
    {
        var screen = new TerminalScreen(40, 8);
        screen.Feed("\u001b[3;8H");
        var card = new TerminalCard();
        card.Show(screen.Snapshot());
        var panel = new Border { Padding = new Thickness(16, 12, 0, 0), Child = card };
        var window = new Window { Owner = this, Content = panel, Width = 520, Height = 300, ShowInTaskbar = false };
        var previousScale = UiScale.Value;
        var samples = new List<(string Case, Int32Rect Expected, Int32Rect? Actual)>();
        void Sample(string name)
        {
            window.UpdateLayout();
            var root = PresentationSource.FromVisual(card)!.RootVisual;
            var origin = root.PointToScreen(new Point());
            var cursor = card.Applied!;
            var cell = new Rect(cursor.CursorColumn * card.CurrentCellWidth, cursor.CursorRow * card.CurrentCellHeight, card.CurrentCellWidth, card.CurrentCellHeight);
            var start = card.PointToScreen(cell.TopLeft) - origin;
            var end = card.PointToScreen(cell.BottomRight) - origin;
            var x = (int)Math.Round(start.X); var y = (int)Math.Round(start.Y);
            samples.Add((name, new Int32Rect(x, y, (int)Math.Round(end.X) - x, (int)Math.Round(end.Y) - y), card.ImeBoundsForChecks));
        }
        try
        {
            window.Show();
            window.Activate();
            if (Keyboard.Focus(card) != card) throw new System.IO.IOException("ET28 无法聚焦输入法测试窗格。");
            foreach (var scale in new[] { 100, 125, 150 })
            {
                UiScale.Value = scale / 100d;
                UiScale.Apply(window);
                Sample($"{scale}% idle");
                card.SetZoomPercent(125);
                Sample($"{scale}% pane zoom");
                card.SetZoomPercent(100);
            }
            panel.Padding = new Thickness(37, 23, 0, 0);
            Sample("150% idle pane moved");
        }
        finally { UiScale.Value = previousScale; window.Close(); }
        Store.Save(Store.FilePath("ime-scale.json"), samples.Select(s => new { s.Case, s.Expected, s.Actual }));
        var failed = samples.Where(s => s.Actual != s.Expected).ToArray();
        if (failed.Length > 0) throw new System.IO.IOException("ET28 输入法客户区像素不匹配 " +
            string.Join(" / ", failed.Select(s => $"{s.Case} expected={s.Expected} actual={s.Actual}")));
        return samples.Count;
    }

    private static void RunTerminalCellGeometryChecks(Action<string,bool> check)
    {
        static (TerminalCard Card,DrawingGroup Drawing) Render(string text)
        {
            var screen=new TerminalScreen(40,4);screen.Feed(text);
            var card=new TerminalCard();card.Show(screen.Snapshot());
            card.Measure(new Size(320,72));card.Arrange(new Rect(0,0,320,72));
            return(card,Draw(card));
        }
        static DrawingGroup Draw(TerminalCard card)
        {
            var group=new DrawingGroup();
            using(var context=group.Open())typeof(TerminalCard).GetMethod("OnRender",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(card,[context]);
            return group;
        }
        static IEnumerable<Drawing> Leaves(Drawing drawing)
        {
            if(drawing is DrawingGroup group)
            {
                foreach(var child in group.Children)foreach(var leaf in Leaves(child))yield return leaf;
            }
            else yield return drawing;
        }
        static (char Character,double X,double Y,FontWeight Weight,Brush Brush)[] Glyphs(Drawing drawing)
        {
            var result=new List<(char,double,double,FontWeight,Brush)>();
            void Visit(Drawing current,Matrix transform)
            {
                if(current is DrawingGroup group)
                {
                    var combined=group.Transform?.Value??Matrix.Identity;combined.Append(transform);
                    foreach(var child in group.Children)Visit(child,combined);
                    return;
                }
                if(current is not GlyphRunDrawing glyph)return;
                var run=glyph.GlyphRun;
                for(var i=0;i<run.Characters.Count;i++)
                {
                    if(char.IsWhiteSpace(run.Characters[i]))continue;
                    var index=run.ClusterMap is {Count:>0}?run.ClusterMap[i]:i;
                    var x=run.BaselineOrigin.X+run.AdvanceWidths.Take(index).Sum();
                    if(run.GlyphOffsets is {Count:>0})x+=run.GlyphOffsets[index].X;
                    var position=transform.Transform(new Point(x,run.BaselineOrigin.Y));
                    result.Add((run.Characters[i],position.X,position.Y,run.GlyphTypeface.Weight,glyph.ForegroundBrush));
                }
            }
            Visit(drawing,Matrix.Identity);
            return result.ToArray();
        }
        static bool Near(double actual,double expected)=>Math.Abs(actual-expected)<0.01;
        static bool AtColumns(Drawing drawing,params int[] columns)
        {
            var glyphs=Glyphs(drawing);
            return glyphs.Length==columns.Length&&glyphs.Select((glyph,index)=>Near(glyph.X,columns[index]*TerminalCard.CellWidth)).All(value=>value);
        }

        var ascii=Render("AAAAAAAAAAB");
        check("ET01 ASCII 字形按固定 8 DIP 单元格定位",AtColumns(ascii.Drawing,Enumerable.Range(0,11).ToArray()));
        var cjk=Render("中文中文中文B");
        check("ET01 中文宽字符占两格且后续字形位于第 12 列",AtColumns(cjk.Drawing,0,2,4,6,8,10,12));
        var colored=Render("中文中文中文\u001b[31;44mB");
        var coloredGlyphs=Glyphs(colored.Drawing);
        check("ET01 换色不改变中文和后续字形位置",AtColumns(colored.Drawing,0,2,4,6,8,10,12)
            &&coloredGlyphs.Select(glyph=>glyph.X).SequenceEqual(Glyphs(cjk.Drawing).Select(glyph=>glyph.X))
            &&Equals(coloredGlyphs[^1].Brush,TerminalCard.BrushFor(1))
            &&Leaves(colored.Drawing).OfType<GeometryDrawing>().Any(drawing=>drawing.Pen is null&&Equals(drawing.Brush,TerminalCard.BrushFor(4))
                &&drawing.Geometry.Bounds==new Rect(96,0,8,18)));
        var bold=Render("A\u001b[1mA中\u001b[22mB");
        var boldGlyphs=Glyphs(bold.Drawing);
        check("ET01 粗体和回退字体保持固定格位置",AtColumns(bold.Drawing,0,1,2,4)&&boldGlyphs[1].Weight.ToOpenTypeWeight()>boldGlyphs[0].Weight.ToOpenTypeWeight()
            &&boldGlyphs.Select(glyph=>glyph.Y).Distinct().Count()==1);
        var multiline=Glyphs(Render("A\r\n中B").Drawing);
        check("ET01 字形行距和宽字符后继列保持固定网格",multiline.Length==3&&Near(multiline[0].X,0)&&Near(multiline[1].X,0)
            &&Near(multiline[2].X,16)&&Near(multiline[1].Y-multiline[0].Y,TerminalCard.CellHeight)&&Near(multiline[2].Y,multiline[1].Y));
        var cursor=Render("中文中文中文B\u001b[1D");
        var cursorGlyph=Glyphs(cursor.Drawing).Last();
        var cursorRect=Leaves(cursor.Drawing).OfType<GeometryDrawing>().Single(drawing=>drawing.Pen is not null).Geometry.Bounds;
        var boundary=typeof(TerminalCard).GetMethod("CellBoundary",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var left=(int)boundary.Invoke(cursor.Card,[new Point(96,9)])!;
        var right=(int)boundary.Invoke(cursor.Card,[new Point(104,9)])!;
        cursor.Card.Select(left,right);
        var selected=Draw(cursor.Card);
        var selection=Leaves(selected).OfType<GeometryDrawing>().Single(drawing=>drawing.Brush is SolidColorBrush {Color.A:110}).Geometry.Bounds;
        check("ET01 光标鼠标命中选择区域与中文字形后继列对齐",Near(cursorGlyph.X,96)&&cursorRect==new Rect(96,0,8,18)
            &&left==12&&right==13&&selection==cursorRect&&cursor.Card.SelectionText=="B"&&AtColumns(selected,0,2,4,6,8,10,12));
    }
}
#endif
