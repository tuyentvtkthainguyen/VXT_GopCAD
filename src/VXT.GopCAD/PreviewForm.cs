using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using VXT.GopCAD.Core;

namespace VXT.GopCAD
{
    /// <summary>
    /// Cửa sổ xem trước kết quả gộp: vẽ giản lược từng bản vẽ đúng vị trí sẽ nằm trong file gộp,
    /// kèm danh sách kích thước / số đối tượng / cảnh báo. Không chặn AutoCAD.
    /// </summary>
    public class PreviewForm : Form
    {
        private readonly Func<MergeOptions> getOptions;
        private readonly Action runMerge;
        private readonly ListView lv = new ListView();
        private readonly PreviewCanvas canvas = new PreviewCanvas();
        private readonly Label lbInfo = new Label();
        private readonly ProgressBar pb = new ProgressBar();
        private readonly Button btnRefresh = new Button();
        private readonly CheckBox ckLines = new CheckBox();
        private bool building, cancel;

        public PreviewForm(Func<MergeOptions> getOptions, Action runMerge)
        {
            this.getOptions = getOptions;
            this.runMerge = runMerge;
            Text = "VXT - Xem trước kết quả gộp";
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1180, 700);
            MinimumSize = new Size(800, 480);
            KeyPreview = true;

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                FixedPanel = FixedPanel.Panel1
            };
            Load += (s, e) => { try { split.SplitterDistance = 420; } catch { } };

            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.Columns.Add("STT", 40);
            lv.Columns.Add("Tên file", 150);
            lv.Columns.Add("Rộng × Cao", 110);
            lv.Columns.Add("Đối tượng", 70, HorizontalAlignment.Right);
            lv.Columns.Add("Layout", 55, HorizontalAlignment.Right);
            lv.Columns.Add("Đơn vị", 80);
            lv.Columns.Add("Ghi chú", 260);
            lv.SelectedIndexChanged += (s, e) =>
            {
                canvas.Selected = lv.SelectedItems.Count > 0 ? (PreviewItem)lv.SelectedItems[0].Tag : null;
                canvas.Invalidate();
            };
            lv.DoubleClick += (s, e) => { if (canvas.Selected != null) canvas.ZoomTo(canvas.Selected); };
            split.Panel1.Controls.Add(lv);

            canvas.Dock = DockStyle.Fill;
            canvas.ItemClicked += it =>
            {
                foreach (ListViewItem li in lv.Items) li.Selected = li.Tag == it;
                var sel = lv.SelectedItems.Cast<ListViewItem>().FirstOrDefault();
                sel?.EnsureVisible();
            };
            split.Panel2.Controls.Add(canvas);

            // ----- Thanh dưới -----
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 64 };
            lbInfo.SetBounds(10, 6, 760, 20);
            lbInfo.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            var lbHelp = new Label
            {
                Text = "Lăn chuột: phóng to/thu nhỏ · Giữ chuột trái/giữa: kéo · Bấm đúp: xem toàn bộ · Bấm vào bản vẽ: chọn",
                ForeColor = Color.DimGray,
                Bounds = new Rectangle(10, 26, 760, 18),
                Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right
            };
            pb.SetBounds(10, 46, 760, 10);
            pb.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            ckLines.Text = "Hiện nét vẽ";
            ckLines.Checked = true;
            ckLines.SetBounds(780, 20, 100, 22);
            ckLines.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            ckLines.CheckedChanged += (s, e) => { canvas.ShowLines = ckLines.Checked; canvas.Invalidate(); };
            btnRefresh.Text = "Cập nhật";
            btnRefresh.SetBounds(884, 16, 90, 30);
            btnRefresh.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            btnRefresh.Click += (s, e) => { if (building) cancel = true; else Build(); };
            var btnGop = new Button { Text = "Gộp ngay", Bounds = new Rectangle(980, 16, 90, 30), Anchor = AnchorStyles.Right | AnchorStyles.Top, Font = new Font(Font, FontStyle.Bold) };
            btnGop.Click += (s, e) => { if (building) return; Close(); runMerge?.Invoke(); };
            var btnClose = new Button { Text = "Đóng", Bounds = new Rectangle(1076, 16, 90, 30), Anchor = AnchorStyles.Right | AnchorStyles.Top };
            btnClose.Click += (s, e) => { if (building) cancel = true; else Close(); };
            bottom.Controls.AddRange(new Control[] { lbInfo, lbHelp, pb, ckLines, btnRefresh, btnGop, btnClose });

            Controls.Add(split);
            Controls.Add(bottom);

            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { if (building) cancel = true; else Close(); } };
            FormClosing += (s, e) => { if (building) { cancel = true; e.Cancel = true; } };
            Shown += (s, e) => Build();
        }

        /// <summary>Đọc lại các file theo tùy chọn hiện tại của hộp thoại gộp và vẽ lại.</summary>
        public void Build()
        {
            if (building) return;
            MergeOptions o;
            try { o = getOptions(); }
            catch (Exception ex) { lbInfo.Text = ex.Message; return; }
            if (o == null || o.Items.Count == 0) { lbInfo.Text = "Chưa có file nào trong danh sách."; return; }

            building = true;
            cancel = false;
            btnRefresh.Text = "Dừng";
            UseWaitCursor = true;
            List<PreviewItem> items;
            try
            {
                var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                using (doc?.LockDocument())
                    items = PreviewEngine.Build(o, () => cancel, (i, n, s) =>
                    {
                        pb.Maximum = Math.Max(1, n);
                        pb.Value = Math.Min(i, pb.Maximum);
                        lbInfo.Text = i < n ? "Đang đọc " + (i + 1) + "/" + n + ": " + s : s;
                        Application.DoEvents();
                    });
            }
            catch (Exception ex)
            {
                lbInfo.Text = "Lỗi: " + ex.Message;
                return;
            }
            finally
            {
                building = false;
                btnRefresh.Text = "Cập nhật";
                UseWaitCursor = false;
            }
            if (IsDisposed) return;

            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (var p in items)
            {
                var notes = new List<string>();
                if (p.Error != null) notes.Add("LỖI: " + p.Error);
                notes.AddRange(p.Warnings);
                if (p.Truncated) notes.Add("Bản vẽ nặng: hình xem trước chỉ vẽ một phần nét.");
                var li = new ListViewItem(new[]
                {
                    p.Index.ToString(),
                    p.Name,
                    p.HasExtents ? Num(p.Width) + " × " + Num(p.Height) : "-",
                    p.EntityCount.ToString(),
                    p.LayoutCount.ToString(),
                    p.Units ?? "",
                    string.Join("; ", notes)
                }) { Tag = p };
                if (p.Error != null) li.ForeColor = Color.Red;
                else if (notes.Count > 0) li.ForeColor = Color.DarkOrange;
                lv.Items.Add(li);
            }
            lv.EndUpdate();

            canvas.Items = items;
            canvas.Placement = o.Placement;
            canvas.ShowLines = ckLines.Checked;
            canvas.ZoomAll();

            int err = items.Count(p => p.Error != null);
            int units = items.Where(p => p.Error == null).Select(p => p.Units).Distinct().Count();
            string s2 = "Xem trước " + items.Count + "/" + o.Items.Count + " file" + (cancel ? " (đã dừng)" : "") +
                        ", " + items.Sum(p => p.LayoutCount) + " layout sẽ chép.";
            if (err > 0) s2 += " " + err + " file lỗi (đỏ) sẽ bị bỏ qua khi gộp.";
            if (units > 1) s2 += " Có file khác đơn vị.";
            if (o.Placement == PlacementMode.GiuToaDo) s2 += " Giữ nguyên tọa độ: các bản vẽ nằm chồng lên nhau.";
            lbInfo.Text = s2;
        }

        private static string Num(double v) => v.ToString(v >= 100 ? "#,0" : "0.##");
    }

    /// <summary>Vùng vẽ: nền tối kiểu AutoCAD, phóng/kéo bằng chuột.</summary>
    internal class PreviewCanvas : Control
    {
        public List<PreviewItem> Items = new List<PreviewItem>();
        public PreviewItem Selected;
        public PlacementMode Placement;
        public bool ShowLines = true;
        public event Action<PreviewItem> ItemClicked;

        private double scale = 1, cx, cy; // tâm nhìn (tọa độ bản vẽ)
        private Point dragFrom;
        private bool dragging, moved;

        private static readonly Color[] Palette =
        {
            Color.FromArgb(0, 200, 255), Color.FromArgb(255, 170, 0), Color.FromArgb(120, 220, 90),
            Color.FromArgb(255, 100, 140), Color.FromArgb(190, 140, 255), Color.FromArgb(255, 230, 90)
        };

        public PreviewCanvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(33, 40, 48);
        }

        public void ZoomAll()
        {
            var ok = Items.Where(i => i.HasExtents).ToList();
            if (ok.Count == 0) { scale = 1; cx = cy = 0; Invalidate(); return; }
            Fit(ok.Min(i => i.MinX), ok.Min(i => Math.Min(i.MinY, i.Label != null ? i.LabelY - i.LabelH : i.MinY)),
                ok.Max(i => i.MaxX), ok.Max(i => i.MaxY));
        }

        public void ZoomTo(PreviewItem it)
        {
            if (it == null || !it.HasExtents) return;
            Fit(it.MinX, it.MinY, it.MaxX, it.MaxY);
        }

        private void Fit(double x0, double y0, double x1, double y1)
        {
            double w = Math.Max(x1 - x0, 1e-6), h = Math.Max(y1 - y0, 1e-6);
            scale = Math.Min(Math.Max(Width - 40, 10) / w, Math.Max(Height - 40, 10) / h);
            cx = (x0 + x1) / 2; cy = (y0 + y1) / 2;
            Invalidate();
        }

        private PointF ToScreen(double x, double y) =>
            new PointF((float)(Width / 2.0 + (x - cx) * scale), (float)(Height / 2.0 - (y - cy) * scale));

        private void ToWorld(Point p, out double x, out double y)
        {
            x = cx + (p.X - Width / 2.0) / scale;
            y = cy - (p.Y - Height / 2.0) / scale;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (Items.Count == 0)
            {
                TextRenderer.DrawText(g, "Chưa có hình xem trước", Font, ClientRectangle, Color.Gray,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            g.SmoothingMode = SmoothingMode.HighSpeed;
            var view = new RectangleF(-50, -50, Width + 100, Height + 100);

            // ---- Nét vẽ ----
            if (ShowLines)
            {
                using (var pen = new Pen(Color.FromArgb(205, 210, 215), 1f))
                using (var penSel = new Pen(Color.FromArgb(255, 240, 120), 1f))
                {
                    foreach (var it in Items)
                    {
                        if (!it.HasExtents || !InView(it, view)) continue;
                        var pn = it == Selected ? penSel : pen;
                        foreach (var a in it.Lines)
                        {
                            int n = a.Length / 2;
                            var pts = new PointF[n];
                            float minx = float.MaxValue, miny = float.MaxValue, maxx = float.MinValue, maxy = float.MinValue;
                            for (int i = 0; i < n; i++)
                            {
                                var q = ToScreen(a[2 * i], a[2 * i + 1]);
                                pts[i] = q;
                                if (q.X < minx) minx = q.X; if (q.X > maxx) maxx = q.X;
                                if (q.Y < miny) miny = q.Y; if (q.Y > maxy) maxy = q.Y;
                            }
                            if (maxx < view.Left || minx > view.Right || maxy < view.Top || miny > view.Bottom) continue;
                            if (maxx - minx < 0.6f && maxy - miny < 0.6f) continue; // nhỏ hơn 1 điểm ảnh
                            try { g.DrawLines(pn, pts); } catch { }
                        }
                    }
                }
            }

            // ---- Khung bao, số thứ tự, tên ----
            using (var f = new Font("Segoe UI", 9f, FontStyle.Bold))
            {
                foreach (var it in Items)
                {
                    if (!it.HasExtents) continue;
                    var c = Palette[(it.Index - 1) % Palette.Length];
                    var p0 = ToScreen(it.MinX, it.MaxY);
                    var p1 = ToScreen(it.MaxX, it.MinY);
                    var r = RectangleF.FromLTRB(p0.X, p0.Y, p1.X, p1.Y);
                    using (var pen = new Pen(it == Selected ? Color.Yellow : c, it == Selected ? 2.5f : 1.2f) { DashStyle = DashStyle.Dash })
                        g.DrawRectangle(pen, r.X, r.Y, Math.Max(r.Width, 1), Math.Max(r.Height, 1));
                    string tag = it.Index + ". " + it.Name;
                    var sz = g.MeasureString(tag, f);
                    float tx = r.X + 2, ty = Placement == PlacementMode.GiuToaDo ? r.Y + 2 + (it.Index - 1) * (sz.Height + 2) : r.Y + 2;
                    using (var bg = new SolidBrush(Color.FromArgb(170, 20, 20, 20)))
                        g.FillRectangle(bg, tx - 1, ty, sz.Width + 2, sz.Height);
                    using (var br = new SolidBrush(it == Selected ? Color.Yellow : c))
                        g.DrawString(tag, f, br, tx, ty);

                    if (it.Label != null)
                    {
                        float hpx = (float)(it.LabelH * scale);
                        if (hpx >= 4)
                            using (var lf = new Font("Arial", Math.Min(hpx, 200f), GraphicsUnit.Pixel))
                            {
                                var lp = ToScreen(it.LabelX, it.LabelY);
                                g.DrawString(it.Label, lf, Brushes.White, lp.X, lp.Y - hpx);
                            }
                    }
                }
            }

            // Thước tỷ lệ đơn giản
            double step = Math.Pow(10, Math.Floor(Math.Log10(120 / scale)));
            float px = (float)(step * scale);
            g.DrawLine(Pens.White, 12, Height - 14, 12 + px, Height - 14);
            g.DrawString(step.ToString("#,0.###"), Font, Brushes.White, 14 + px, Height - 22);
        }

        private bool InView(PreviewItem it, RectangleF view)
        {
            var p0 = ToScreen(it.MinX, it.MaxY);
            var p1 = ToScreen(it.MaxX, it.MinY);
            return !(p1.X < view.Left || p0.X > view.Right || p1.Y < view.Top || p0.Y > view.Bottom);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            ToWorld(e.Location, out double wx, out double wy);
            double k = e.Delta > 0 ? 1.25 : 0.8;
            scale *= k;
            // giữ điểm dưới con trỏ đứng yên
            cx = wx - (e.X - Width / 2.0) / scale;
            cy = wy + (e.Y - Height / 2.0) / scale;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Middle)
            {
                dragging = true; moved = false; dragFrom = e.Location; Cursor = Cursors.SizeAll;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            int dx = e.X - dragFrom.X, dy = e.Y - dragFrom.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 2) moved = true;
            cx -= dx / scale; cy += dy / scale;
            dragFrom = e.Location;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool click = dragging && !moved && e.Button == MouseButtons.Left;
            dragging = false; Cursor = Cursors.Default;
            if (!click) return;
            ToWorld(e.Location, out double x, out double y);
            // Bản vẽ nhỏ nhất chứa điểm bấm (khi chồng nhau thì chọn cái nhỏ)
            var hit = Items.Where(i => i.HasExtents && x >= i.MinX && x <= i.MaxX && y >= i.MinY && y <= i.MaxY)
                           .OrderBy(i => i.Width * i.Height).FirstOrDefault();
            Selected = hit;
            Invalidate();
            if (hit != null) ItemClicked?.Invoke(hit);
        }

        protected override void OnDoubleClick(EventArgs e) => ZoomAll();
    }
}
