using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.PlottingServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Font = System.Drawing.Font;

namespace VXT.GopCAD.DanhSo
{
    /// <summary>Thiết lập in hàng loạt.</summary>
    public class InSettings
    {
        public string Device = "DWG To PDF.pc3";
        public string Media = "";            // tên chuẩn (canonical) của khổ giấy
        public string StyleSheet = "monochrome.ctb";
        public bool Merge = true;            // gộp 1 file PDF nhiều trang
        public string OutPath = "";          // file PDF (gộp) hoặc thư mục (file lẻ)
        public bool ToFile = true;
        public bool ByGroup;                 // mỗi nhóm bản vẽ 1 file PDF (tên file = tên nhóm)
    }

    /// <summary>In / xuất PDF hàng loạt theo thứ tự số bản vẽ. Chỉ in ra máy in hoặc file trên máy, không gửi dữ liệu đi đâu.</summary>
    public static class InEngine
    {
        public static bool IsPdf(string device) => device.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) >= 0;

        public static List<string> Devices()
        {
            var psv = PlotSettingsValidator.Current;
            psv.RefreshLists(new PlotSettings(true));
            return psv.GetPlotDeviceList().Cast<string>().Where(d => !d.Equals("None", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public static List<string> StyleSheets()
        {
            var psv = PlotSettingsValidator.Current;
            return psv.GetPlotStyleSheetList().Cast<string>().ToList();
        }

        /// <summary>Danh sách khổ giấy của máy in: (tên chuẩn, tên hiển thị).</summary>
        public static List<KeyValuePair<string, string>> Media(Database db, string device)
        {
            var r = new List<KeyValuePair<string, string>>();
            using (var tr = db.TransactionManager.StartTransaction())
            using (var ps = new PlotSettings(true))
            {
                var psv = PlotSettingsValidator.Current;
                psv.SetPlotConfigurationName(ps, device, null);
                psv.RefreshLists(ps);
                foreach (string m in psv.GetCanonicalMediaNameList(ps))
                    r.Add(new KeyValuePair<string, string>(m, psv.GetLocaleMediaName(ps, m)));
                tr.Commit();
            }
            return r;
        }

        private static string SafeName(string s)
        {
            s = Regex.Replace(s ?? "", @"[\\/:*?""<>|]", "-").Trim();
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }

        public static string GroupOf(SheetItem it) => string.IsNullOrWhiteSpace(it.Group) ? "Chưa nhóm" : it.Group.Trim();

        public static string FileNameOf(SheetItem it, int i) =>
            SafeName((it.Number != "" ? it.Number : (i + 1).ToString("00")) + (it.Name != "" ? " - " + it.Name : "")) + ".pdf";

        /// <summary>
        /// Ma trận WCS → DCS của khung nhìn Model (cửa sổ in trong Model tính theo DCS).
        /// Bản vẽ có TARGET khác gốc toạ độ (vd. 180049,133835,-43045) mà dùng thẳng toạ độ WCS thì cửa sổ in lệch ra vùng trống → PDF trắng.
        /// </summary>
        private static Matrix3d ModelWcsToDcs(Document doc, Transaction tr)
        {
            ViewTableRecord v = null;
            try { v = doc.Editor.GetCurrentView(); } catch { }
            if (v != null)
                using (v)
                    return (Matrix3d.Rotation(-v.ViewTwist, v.ViewDirection, v.Target) *
                            Matrix3d.Displacement(v.Target - Point3d.Origin) *
                            Matrix3d.PlaneToWorld(v.ViewDirection)).Inverse();
            var vt = (ViewportTable)tr.GetObject(doc.Database.ViewportTableId, OpenMode.ForRead);
            if (!vt.Has("*Active")) return Matrix3d.Identity;
            var a = (ViewportTableRecord)tr.GetObject(vt["*Active"], OpenMode.ForRead);
            return (Matrix3d.Rotation(-a.ViewTwist, a.ViewDirection, a.Target) *
                    Matrix3d.Displacement(a.Target - Point3d.Origin) *
                    Matrix3d.PlaneToWorld(a.ViewDirection)).Inverse();
        }

        /// <summary>Thiết lập in cho 1 tờ (chuyển sang layout chứa tờ đó; khung trong Model in theo cửa sổ DCS, vừa khổ, tự xoay).</summary>
        private static PlotInfo MakeInfo(Document doc, Transaction tr, SheetItem it, InSettings s)
        {
            var btr = (BlockTableRecord)tr.GetObject(it.SpaceId, OpenMode.ForRead);
            var layout = (Layout)tr.GetObject(btr.LayoutId, OpenMode.ForRead);
            // PlotEngine chỉ in được layout đang hiện hành (tránh lỗi eLayoutNotCurrent)
            var lm = LayoutManager.Current;
            if (!lm.CurrentLayout.Equals(layout.LayoutName, StringComparison.OrdinalIgnoreCase))
                lm.CurrentLayout = layout.LayoutName;
            // khung có thể đã bị di chuyển / sửa sau khi chọn: lấy lại phạm vi hiện tại
            if (!it.IsLayout && !it.FrameId.IsNull && it.FrameId.IsValid && !it.FrameId.IsErased)
                try
                {
                    var e = ((Entity)tr.GetObject(it.FrameId, OpenMode.ForRead)).GeometricExtents;
                    it.Min = e.MinPoint; it.Max = e.MaxPoint;
                }
                catch { }
            var pi = new PlotInfo { Layout = btr.LayoutId };
            var ps = new PlotSettings(layout.ModelType);
            ps.CopyFrom(layout);
            var psv = PlotSettingsValidator.Current;
            psv.SetPlotConfigurationName(ps, s.Device, null);
            psv.RefreshLists(ps);
            if (s.Media != "") try { psv.SetCanonicalMediaName(ps, s.Media); } catch { }
            if (!it.IsLayout)
            {
                double z = it.Min.Z;
                var pts = new[] { new Point3d(it.Min.X, it.Min.Y, z), new Point3d(it.Max.X, it.Min.Y, z), new Point3d(it.Max.X, it.Max.Y, z), new Point3d(it.Min.X, it.Max.Y, z) };
                if (layout.ModelType)
                {
                    var m = ModelWcsToDcs(doc, tr);
                    pts = pts.Select(p => p.TransformBy(m)).ToArray();
                }
                double x0 = pts.Min(p => p.X), x1 = pts.Max(p => p.X), y0 = pts.Min(p => p.Y), y1 = pts.Max(p => p.Y);
                psv.SetPlotWindowArea(ps, new Extents2d(x0, y0, x1, y1));
                psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Window);
                psv.SetUseStandardScale(ps, true);
                psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                psv.SetPlotCentered(ps, true);
                // xoay giấy theo hướng khung
                psv.SetPlotRotation(ps, PlotRotation.Degrees000);
                var paper = ps.PlotPaperSize;
                bool paperLand = paper.X >= paper.Y, frameLand = (x1 - x0) >= (y1 - y0);
                if (paperLand != frameLand) psv.SetPlotRotation(ps, PlotRotation.Degrees090);
            }
            else
            {
                psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Layout);
            }
            if (s.StyleSheet != "") try { psv.SetCurrentStyleSheet(ps, s.StyleSheet); } catch { }
            pi.OverrideSettings = ps;
            var piv = new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled };
            piv.Validate(pi);
            return pi;
        }

        /// <summary>
        /// Xem trước bản in (cửa sổ Preview của AutoCAD), có nút tờ trước / tờ sau.
        /// Trả về true nếu người dùng bấm nút In (Plot) trong cửa sổ xem trước.
        /// </summary>
        public static bool Preview(Document doc, List<SheetItem> items, InSettings s, int start, out string error)
        {
            error = null;
            var use = items.Where(i => i.Use && (i.FrameId.IsNull || (i.FrameId.IsValid && !i.FrameId.IsErased))).ToList();
            if (use.Count == 0) { error = "Không có bản vẽ nào được chọn."; return false; }
            if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting) { error = "AutoCAD đang in việc khác, hãy thử lại sau."; return false; }
            int k = Math.Max(0, Math.Min(start, use.Count - 1));
            object oldBg = AcApp.GetSystemVariable("BACKGROUNDPLOT");
            string oldLayout = LayoutManager.Current.CurrentLayout;
            AcApp.SetSystemVariable("BACKGROUNDPLOT", 0);
            bool plot = false;
            try
            {
                while (true)
                {
                    PreviewEndPlotStatus st;
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var pi = MakeInfo(doc, tr, use[k], s);
                        int flags = (int)PreviewEngineFlags.Plot;
                        if (k > 0) flags |= (int)PreviewEngineFlags.PreviousSheet;
                        if (k < use.Count - 1) flags |= (int)PreviewEngineFlags.NextSheet;
                        using (var pe = PlotFactory.CreatePreviewEngine(flags))
                        using (var ppd = new PlotProgressDialog(true, 1, false))
                        {
                            ppd.set_PlotMsgString(PlotMessageIndex.DialogTitle, $"VXT - Xem trước tờ {k + 1}/{use.Count}");
                            ppd.LowerPlotProgressRange = 0; ppd.UpperPlotProgressRange = 100; ppd.PlotProgressPos = 0;
                            ppd.OnBeginPlot();
                            ppd.IsVisible = false;
                            pe.BeginPlot(ppd, null);
                            pe.BeginDocument(pi, doc.Name, null, 1, false, "");
                            ppd.OnBeginSheet();
                            pe.BeginPage(new PlotPageInfo(), pi, true, null);
                            pe.BeginGenerateGraphics(null);
                            pe.EndGenerateGraphics(null);
                            var pepi = new PreviewEndPlotInfo();
                            pe.EndPage(pepi);
                            st = pepi.Status;
                            ppd.OnEndSheet();
                            pe.EndDocument(null);
                            ppd.PlotProgressPos = 100;
                            ppd.OnEndPlot();
                            pe.EndPlot(null);
                        }
                        tr.Commit();
                    }
                    if (st == PreviewEndPlotStatus.Next && k < use.Count - 1) k++;
                    else if (st == PreviewEndPlotStatus.Previous && k > 0) k--;
                    else { plot = st == PreviewEndPlotStatus.Plot; break; }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                AcApp.SetSystemVariable("BACKGROUNDPLOT", oldBg);
                try
                {
                    using (doc.LockDocument())
                        if (!LayoutManager.Current.CurrentLayout.Equals(oldLayout, StringComparison.OrdinalIgnoreCase))
                            LayoutManager.Current.CurrentLayout = oldLayout;
                }
                catch { }
            }
            return plot;
        }

        /// <summary>In các bản vẽ theo thứ tự danh sách. Trả về thông báo.</summary>
        public static string Plot(Document doc, List<SheetItem> items, InSettings s)
        {
            // bỏ các khung đã bị xoá khỏi bản vẽ sau khi chọn
            var use = items.Where(i => i.Use && (i.FrameId.IsNull || (i.FrameId.IsValid && !i.FrameId.IsErased))).ToList();
            if (use.Count == 0) return "Không có bản vẽ nào được chọn.";
            bool byGroup = s.ToFile && s.ByGroup;
            // nhóm: gom các tờ cùng nhóm liền nhau (giữ thứ tự xuất hiện của nhóm và thứ tự tờ trong nhóm)
            if (byGroup) use = use.GroupBy(GroupOf).SelectMany(g => g).ToList();
            string Key(int k) => !s.ToFile || (s.Merge && !byGroup) ? "*" : byGroup ? GroupOf(use[k]) : "#" + k;
            var groupFiles = new List<string>();
            if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
                return "AutoCAD đang in việc khác, hãy thử lại sau.";
            var db = doc.Database;
            object oldBg = AcApp.GetSystemVariable("BACKGROUNDPLOT");
            string oldLayout = LayoutManager.Current.CurrentLayout;
            AcApp.SetSystemVariable("BACKGROUNDPLOT", 0);
            int done = 0;
            var files = new List<string>();
            // chia thành từng "việc in": mỗi file PDF (gộp / lẻ / nhóm) chạy 1 phiên in riêng → file đóng gọn, mở được ngay
            var jobs = new List<(string file, List<SheetItem> sheets)>();
            for (int i = 0; i < use.Count; i++)
            {
                bool firstOfDoc = i == 0 || Key(i) != Key(i - 1);
                if (firstOfDoc)
                {
                    var it = use[i];
                    string f = !s.ToFile ? null
                        : byGroup ? Path.Combine(s.OutPath, SafeName(GroupOf(it)) + ".pdf")
                        : s.Merge ? s.OutPath : Path.Combine(s.OutPath, FileNameOf(it, i));
                    jobs.Add((f, new List<SheetItem>()));
                    if (byGroup) groupFiles.Add($"{GroupOf(it)} → {Path.GetFileName(f)}");
                }
                jobs[jobs.Count - 1].sheets.Add(use[i]);
            }
            bool cancelled = false;
            try
            {
                foreach (var job in jobs)
                {
                    if (cancelled) break;
                    if (job.file != null)
                    {
                        // file cũ đang mở trong trình xem PDF thì không ghi đè được
                        try { if (File.Exists(job.file)) File.Delete(job.file); }
                        catch { throw new IOException($"File \"{Path.GetFileName(job.file)}\" đang được mở ở chương trình khác (trình xem PDF?). Hãy đóng file đó rồi in lại."); }
                    }
                    using (doc.LockDocument())
                    using (var tr = db.TransactionManager.StartTransaction())
                    using (var pe = PlotFactory.CreatePublishEngine())
                    using (var ppd = new PlotProgressDialog(false, job.sheets.Count, true))
                    {
                        ppd.set_PlotMsgString(PlotMessageIndex.DialogTitle, "VXT - In hàng loạt" + (job.file != null ? " → " + Path.GetFileName(job.file) : ""));
                        ppd.set_PlotMsgString(PlotMessageIndex.CancelJobButtonMessage, "Dừng in");
                        ppd.set_PlotMsgString(PlotMessageIndex.CancelSheetButtonMessage, "Bỏ tờ này");
                        ppd.set_PlotMsgString(PlotMessageIndex.SheetSetProgressCaption, "Tiến độ");
                        ppd.set_PlotMsgString(PlotMessageIndex.SheetProgressCaption, "Tờ đang in");
                        ppd.LowerPlotProgressRange = 0;
                        ppd.UpperPlotProgressRange = 100;
                        ppd.PlotProgressPos = 0;
                        ppd.OnBeginPlot();
                        ppd.IsVisible = true;
                        pe.BeginPlot(ppd, null);
                        for (int j = 0; j < job.sheets.Count; j++)
                        {
                            var it = job.sheets[j];
                            var pi = MakeInfo(doc, tr, it, s);
                            if (j == 0) pe.BeginDocument(pi, doc.Name, null, 1, s.ToFile, job.file);
                            ppd.StatusMsgString = $"Đang in {done + 1}/{use.Count}: {it.Number} {it.Name}";
                            ppd.OnBeginSheet();
                            ppd.LowerSheetProgressRange = 0;
                            ppd.UpperSheetProgressRange = 100;
                            ppd.SheetProgressPos = 0;
                            pe.BeginPage(new PlotPageInfo(), pi, j == job.sheets.Count - 1, null);
                            pe.BeginGenerateGraphics(null);
                            ppd.SheetProgressPos = 50;
                            pe.EndGenerateGraphics(null);
                            pe.EndPage(null);
                            ppd.SheetProgressPos = 100;
                            ppd.OnEndSheet();
                            ppd.PlotProgressPos = (int)(100.0 * (j + 1) / job.sheets.Count);
                            done++;
                        }
                        pe.EndDocument(null);
                        ppd.PlotProgressPos = 100;
                        ppd.OnEndPlot();
                        pe.EndPlot(null);
                        cancelled = ppd.IsPlotCancelled;
                        tr.Commit();
                    }
                    if (job.file != null) files.Add(job.file);
                }
            }
            finally
            {
                AcApp.SetSystemVariable("BACKGROUNDPLOT", oldBg);
                try
                {
                    using (doc.LockDocument())
                        if (!LayoutManager.Current.CurrentLayout.Equals(oldLayout, StringComparison.OrdinalIgnoreCase))
                            LayoutManager.Current.CurrentLayout = oldLayout;
                }
                catch { }
            }
            // kiểm tra file PDF thật sự ghi xong, đọc được
            var bad = new List<string>();
            foreach (var f in files)
            {
                var why = CheckPdf(f);
                if (why != null) bad.Add($"{Path.GetFileName(f)}: {why}");
            }
            string msg = $"Đã in {done}/{use.Count} bản vẽ theo thứ tự ({use[0].Number} … {use[use.Count - 1].Number}).";
            if (byGroup) msg += $"\n{files.Count} file PDF theo nhóm trong thư mục: " + s.OutPath + "\n" + string.Join("\n", groupFiles);
            else if (s.ToFile) msg += s.Merge ? "\nFile PDF: " + s.OutPath : $"\n{files.Count} file PDF trong thư mục: " + s.OutPath;
            else msg += "\nĐã gửi tới máy in: " + s.Device;
            if (cancelled) msg += "\n(Đã dừng in giữa chừng.)";
            if (bad.Count > 0) msg += "\n\nCẢNH BÁO – file PDF chưa đúng:\n" + string.Join("\n", bad);
            return msg;
        }

        /// <summary>null nếu file PDF hợp lệ (có đầu %PDF và kết thúc %%EOF); ngược lại là lý do.</summary>
        public static string CheckPdf(string f)
        {
            try
            {
                for (int k = 0; k < 20; k++)          // driver PDF có thể ghi xong chậm 1 chút
                {
                    var fi = new FileInfo(f);
                    if (fi.Exists && fi.Length > 0)
                    {
                        try
                        {
                            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                var head = new byte[5];
                                fs.Read(head, 0, 5);
                                if (System.Text.Encoding.ASCII.GetString(head) != "%PDF-") return "không phải định dạng PDF";
                                int n = (int)Math.Min(2048, fs.Length);
                                fs.Seek(-n, SeekOrigin.End);
                                var tail = new byte[n];
                                fs.Read(tail, 0, n);
                                if (System.Text.Encoding.ASCII.GetString(tail).Contains("%%EOF")) return null;
                            }
                        }
                        catch (IOException) { }
                    }
                    System.Threading.Thread.Sleep(250);
                }
                return File.Exists(f) ? "file chưa ghi xong / bị hỏng" : "không tạo được file";
            }
            catch (Exception ex) { return ex.Message; }
        }
    }

    /// <summary>Hộp thoại in hàng loạt / xuất PDF theo thứ tự.</summary>
    public class InPdfForm : Form
    {
        private readonly Document doc;
        private readonly Database db;
        public List<SheetItem> Items { get; private set; } = new List<SheetItem>();
        public InSettings S { get; } = new InSettings();
        private readonly DanhSoSettings ds = DanhSoSettings.Load();
        private List<KeyValuePair<string, string>> media = new List<KeyValuePair<string, string>>();

        private readonly RadioButton rbFrame = new RadioButton(), rbLayout = new RadioButton(), rbPick = new RadioButton();
        private readonly List<SheetItem> picked = new List<SheetItem>();   // khung người dùng tự pick
        private readonly TextBox tbPattern = new TextBox(), tbOut = new TextBox();
        private readonly ComboBox cbDevice = new ComboBox(), cbMedia = new ComboBox(), cbCtb = new ComboBox(), cbSort = new ComboBox();
        private readonly RadioButton rbMerge = new RadioButton(), rbSplit = new RadioButton(), rbGroup = new RadioButton();
        private readonly TextBox tbGroup = new TextBox();
        // cách đọc tên dự án đã chọn (thuộc tính khung tên hoặc vị trí tương đối trong khung)
        private string projTag;
        private Point2d? projUV;
        private readonly DataGridView grid = new DataGridView();
        private readonly Label lbCount = new Label();
        private bool loading;

        public InPdfForm(Document doc)
        {
            this.doc = doc; db = doc.Database;
            Text = "VXT - In hàng loạt / Xuất PDF theo thứ tự";
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            ClientSize = new Size(1000, 620);
            MinimumSize = new Size(860, 560);

            var left = new Panel { AutoScroll = true, Bounds = new Rectangle(8, 8, 380, 604), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left };
            Controls.Add(left);
            int y = 0;
            rbFrame.Text = "Khung theo tên block"; rbFrame.SetBounds(4, y, 150, 22);
            rbLayout.Text = "Layout"; rbLayout.SetBounds(156, y, 70, 22);
            rbPick.Text = "Tự pick khung"; rbPick.SetBounds(232, y, 140, 22);
            left.Controls.AddRange(new Control[] { rbFrame, rbLayout, rbPick });
            y += 28;
            left.Controls.Add(new Label { Text = "Lọc tên block khung:", Bounds = new Rectangle(4, y + 3, 120, 20) });
            tbPattern.SetBounds(126, y, 160, 23);
            var btnFind = new Button { Text = "Tìm lại", Bounds = new Rectangle(292, y - 1, 80, 26) };
            left.Controls.AddRange(new Control[] { tbPattern, btnFind });
            y += 30;
            left.Controls.Add(new Label { Text = "Thứ tự in:", Bounds = new Rectangle(4, y + 3, 120, 20) });
            cbSort.SetBounds(126, y, 246, 23); cbSort.DropDownStyle = ComboBoxStyle.DropDownList;
            cbSort.Items.AddRange(new object[] { "Theo số bản vẽ (KC-01, KC-02...)", "Theo vị trí (như khi đánh số)" });
            left.Controls.Add(cbSort);
            y += 36;

            var gP = new GroupBox { Text = "Máy in / khổ giấy", Bounds = new Rectangle(0, y, 376, 120) };
            gP.Controls.Add(new Label { Text = "Máy in:", Bounds = new Rectangle(10, 24, 60, 20) });
            cbDevice.SetBounds(80, 21, 286, 23); cbDevice.DropDownStyle = ComboBoxStyle.DropDownList;
            gP.Controls.Add(new Label { Text = "Khổ giấy:", Bounds = new Rectangle(10, 54, 60, 20) });
            cbMedia.SetBounds(80, 51, 286, 23); cbMedia.DropDownStyle = ComboBoxStyle.DropDownList;
            gP.Controls.Add(new Label { Text = "Kiểu nét:", Bounds = new Rectangle(10, 84, 60, 20) });
            cbCtb.SetBounds(80, 81, 286, 23); cbCtb.DropDownStyle = ComboBoxStyle.DropDownList;
            gP.Controls.AddRange(new Control[] { cbDevice, cbMedia, cbCtb });
            left.Controls.Add(gP);
            y += 126;
            left.Controls.Add(new Label
            {
                Text = "Khung trong Model in vừa khổ giấy, tự xoay ngang/dọc theo khung. Layout in theo thiết lập trang của layout.",
                Bounds = new Rectangle(4, y, 372, 34), ForeColor = Color.DimGray
            });
            y += 40;

            var gO = new GroupBox { Text = "Kết quả (máy in PDF)", Bounds = new Rectangle(0, y, 376, 136) };
            rbMerge.Text = "Gộp 1 file PDF nhiều trang theo thứ tự"; rbMerge.SetBounds(10, 22, 350, 22); rbMerge.Checked = true;
            rbSplit.Text = "Mỗi bản vẽ 1 file (đặt tên \"Số - Tên.pdf\")"; rbSplit.SetBounds(10, 46, 350, 22);
            rbGroup.Text = "Mỗi NHÓM bản vẽ 1 file (tên file = tên nhóm)"; rbGroup.SetBounds(10, 70, 350, 22);
            tbOut.SetBounds(10, 100, 284, 23);
            var btnOut = new Button { Text = "...", Bounds = new Rectangle(300, 99, 66, 25) };
            gO.Controls.AddRange(new Control[] { rbMerge, rbSplit, rbGroup, tbOut, btnOut });
            left.Controls.Add(gO);
            y += 142;
            left.Controls.Add(new Label
            {
                Text = "Chỉ in ra máy in / file trên máy này, không gửi dữ liệu đi đâu.",
                Bounds = new Rectangle(4, y, 372, 20), ForeColor = Color.DimGray
            });
            y += 24;

            // ---- tự pick khung tên theo ý muốn
            var gK = new GroupBox { Text = "Tự chọn khung để in (pick trên bản vẽ)", Bounds = new Rectangle(0, y, 376, 250) };
            var bPick = new Button { Text = "➕ Pick từng khung tên (block)", Bounds = new Rectangle(10, 22, 356, 28), TextAlign = ContentAlignment.MiddleLeft };
            var bSame = new Button { Text = "➕ Pick 1 khung mẫu → lấy mọi khung cùng tên", Bounds = new Rectangle(10, 54, 356, 28), TextAlign = ContentAlignment.MiddleLeft };
            var bWin = new Button { Text = "➕ Chọn vùng 2 góc (khung không phải block)", Bounds = new Rectangle(10, 86, 356, 28), TextAlign = ContentAlignment.MiddleLeft };
            gK.Controls.AddRange(new Control[] { bPick, bSame, bWin });
            gK.Controls.Add(new Label { Text = "Pick từng cái: in đúng thứ tự pick. Quét vùng: xếp theo hàng.", Bounds = new Rectangle(10, 120, 356, 20), ForeColor = Color.DimGray });
            // nhóm bản vẽ: khung pick vào nhóm đang chọn; mỗi nhóm xuất 1 file PDF trong cùng 1 lần in
            gK.Controls.Add(new Label { Text = "Nhóm đang pick:", Bounds = new Rectangle(10, 147, 100, 20) });
            tbGroup.SetBounds(112, 144, 150, 23); tbGroup.Text = "Nhóm 1";
            var bNew = new Button { Text = "Nhóm mới", Bounds = new Rectangle(268, 143, 98, 25) };
            var bSet = new Button { Text = "Gán nhóm cho dòng đang chọn", Bounds = new Rectangle(10, 176, 210, 26) };
            var bSortG = new Button { Text = "Xếp theo nhóm", Bounds = new Rectangle(226, 176, 140, 26) };
            var bProj = new Button { Text = "🏷 Nhóm theo TÊN DỰ ÁN (pick chữ tên dự án trong 1 khung)", Bounds = new Rectangle(10, 210, 356, 28), TextAlign = ContentAlignment.MiddleLeft };
            new ToolTip().SetToolTip(bProj, "Pick chữ tên dự án / công trình trong khung tên của 1 tờ (chữ rời hoặc thuộc tính).\nMọi tờ đọc chữ ở cùng vị trí → tự chia nhóm theo tên dự án, mỗi dự án 1 file PDF.");
            bProj.Click += (s, e) => Pick(3);
            gK.Controls.AddRange(new Control[] { tbGroup, bNew, bSet, bSortG, bProj });
            bNew.Click += (s, e) => NewGroup();
            bSet.Click += (s, e) => SetGroup();
            bSortG.Click += (s, e) => { Items = Items.GroupBy(InEngine.GroupOf).SelectMany(g => g).ToList(); if (rbPick.Checked) { picked.Clear(); picked.AddRange(Items); Items = picked; } Fill(); };
            left.Controls.Add(gK);
            bPick.Click += (s, e) => Pick(0);
            bSame.Click += (s, e) => Pick(1);
            bWin.Click += (s, e) => Pick(2);

            grid.SetBounds(396, 8, 596, 556);
            grid.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            grid.AllowUserToAddRows = false; grid.AllowUserToDeleteRows = false;
            grid.RowHeadersVisible = false; grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "In", Width = 40 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Trang", Width = 50, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Số bản vẽ", Width = 90, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Tên bản vẽ", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Nhóm (sửa được)", Width = 120 });
            Controls.Add(grid);

            int bx = 396;
            void Btn(string t, int w, EventHandler h) { var b = new Button { Text = t, Bounds = new Rectangle(bx, 548, w, 26), Anchor = AnchorStyles.Bottom | AnchorStyles.Left }; b.Click += h; Controls.Add(b); bx += w + 6; }
            Btn("▲ Lên", 66, (s, e) => MoveRow(-1));
            Btn("▼ Xuống", 70, (s, e) => MoveRow(1));
            Btn("Chọn hết", 70, (s, e) => { foreach (var it in Items) it.Use = true; Fill(); });
            Btn("Bỏ chọn", 66, (s, e) => { foreach (var it in Items) it.Use = false; Fill(); });
            Btn("✖ Bỏ dòng", 76, (s, e) => RemoveRow());
            lbCount.SetBounds(bx + 6, 552, 120, 20); lbCount.Anchor = AnchorStyles.Bottom | AnchorStyles.Left; Controls.Add(lbCount);

            var btnPrev = new Button { Text = "👁 XEM TRƯỚC", Bounds = new Rectangle(668, 580, 116, 30), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            var btnGo = new Button { Text = "BẮT ĐẦU IN", Bounds = new Rectangle(790, 580, 112, 30), Font = new Font(Font, FontStyle.Bold), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            var btnClose = new Button { Text = "Đóng", Bounds = new Rectangle(908, 580, 84, 30), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            btnPrev.Click += (s, e) => PreviewSheets();
            btnClose.Click += (s, e) => Close();
            new ToolTip().SetToolTip(btnPrev, "Xem trước bản in (bắt đầu từ tờ đang chọn), có nút tờ trước / tờ sau; bấm In trong cửa sổ xem trước để in luôn");
            Controls.AddRange(new Control[] { btnPrev, btnGo, btnClose });
            CancelButton = btnClose;
            grid.Height = 532;

            // giá trị ban đầu
            loading = true;
            tbPattern.Text = ds.Pattern;
            cbSort.SelectedIndex = 0;
            rbLayout.Checked = ds.LayoutMode; rbFrame.Checked = !ds.LayoutMode;
            try
            {
                foreach (var d in InEngine.Devices()) cbDevice.Items.Add(d);
                int k = cbDevice.Items.IndexOf("DWG To PDF.pc3");
                cbDevice.SelectedIndex = k >= 0 ? k : (cbDevice.Items.Count > 0 ? 0 : -1);
                cbCtb.Items.Add("(giữ nguyên)");
                foreach (var c in InEngine.StyleSheets()) cbCtb.Items.Add(c);
                int m = cbCtb.Items.IndexOf("monochrome.ctb");
                cbCtb.SelectedIndex = m >= 0 ? m : 0;
            }
            catch { }
            string dir = Path.GetDirectoryName(db.Filename ?? "");
            if (!Directory.Exists(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            tbOut.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(doc.Name) + ".pdf");
            loading = false;

            cbDevice.SelectedIndexChanged += (s, e) => LoadMedia();
            rbFrame.CheckedChanged += (s, e) => { if (!loading) LoadItems(); };
            rbPick.CheckedChanged += (s, e) => { if (!loading && rbPick.Checked) LoadItems(); };
            cbSort.SelectedIndexChanged += (s, e) => { if (!loading) LoadItems(); };
            btnFind.Click += (s, e) => LoadItems();
            rbSplit.CheckedChanged += (s, e) => FixOut();
            rbGroup.CheckedChanged += (s, e) => FixOut();
            btnOut.Click += (s, e) => ChooseOut();
            btnGo.Click += (s, e) => Go();
            grid.CurrentCellDirtyStateChanged += (s, e) => { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            grid.CellValueChanged += (s, e) =>
            {
                if (loading || e.RowIndex < 0) return;
                if (e.ColumnIndex == 4) { Items[e.RowIndex].Group = Convert.ToString(grid.Rows[e.RowIndex].Cells[4].Value ?? "").Trim(); return; }
                if (e.ColumnIndex != 0) return;
                Items[e.RowIndex].Use = (bool)(grid.Rows[e.RowIndex].Cells[0].Value ?? false);
                BeginInvoke((Action)Fill);
            };

            LoadMedia();
            LoadItems();
            // nới cao hộp thoại cho nhóm "Tự chọn khung" + nhóm bản vẽ (các điều khiển neo theo mép tự giãn theo)
            MinimumSize = new Size(860, 720);
            ClientSize = new Size(1000, 700);
        }

        private void LoadMedia()
        {
            cbMedia.Items.Clear();
            media.Clear();
            if (cbDevice.SelectedItem == null) return;
            try { media = InEngine.Media(db, (string)cbDevice.SelectedItem); } catch { }
            foreach (var m in media) cbMedia.Items.Add(m.Value);
            int k = media.FindIndex(m => Regex.IsMatch(m.Value, @"A3", RegexOptions.IgnoreCase) && m.Value.IndexOf("full bleed", StringComparison.OrdinalIgnoreCase) >= 0);
            if (k < 0) k = media.FindIndex(m => Regex.IsMatch(m.Value, @"\bA3\b", RegexOptions.IgnoreCase));
            cbMedia.SelectedIndex = k >= 0 ? k : (cbMedia.Items.Count > 0 ? 0 : -1);
            bool pdf = InEngine.IsPdf((string)cbDevice.SelectedItem);
            rbMerge.Enabled = rbSplit.Enabled = rbGroup.Enabled = tbOut.Enabled = pdf;
        }

        private void LoadItems()
        {
            if (rbPick.Checked)
            {
                // khung tự pick: giữ đúng danh sách + thứ tự người dùng đã chọn
                Items = picked;
                Fill();
                return;
            }
            ds.LayoutMode = rbLayout.Checked;
            if (ds.LayoutMode) Items = DanhSoEngine.Layouts(db);
            else
            {
                if (tbPattern.Text.Trim() == "") { Items = new List<SheetItem>(); Fill(); return; }
                Items = DanhSoEngine.Sort(DanhSoEngine.FindFrames(db, db.CurrentSpaceId, tbPattern.Text.Trim(), null), ds.Order);
            }
            DanhSoEngine.ReadNumbers(db, Items, ds);
            if (ds.LayoutMode) foreach (var it in Items) if (it.Number == "") it.Number = it.SpaceName;
            if (cbSort.SelectedIndex == 0)
            {
                var numbered = Items.Where(i => i.Number != "").ToList();
                numbered.Sort((a, b) => DanhSoEngine.NaturalCompare(a.Number, b.Number));
                Items = numbered.Concat(Items.Where(i => i.Number == "")).ToList();
            }
            Fill();
        }

        private void Fill()
        {
            loading = true;
            grid.Rows.Clear();
            int p = 0;
            foreach (var it in Items) grid.Rows.Add(it.Use, it.Use ? (++p).ToString() : "", it.Number, it.Name, it.Group);
            lbCount.Text = $"{Items.Count(i => i.Use)}/{Items.Count} bản vẽ";
            loading = false;
        }

        /// <summary>Ẩn hộp thoại để người dùng pick khung trên bản vẽ (0: từng block, 1: mọi block cùng tên, 2: vùng 2 góc).</summary>
        private void Pick(int mode) => InCmd(() => PickCore(mode));

        private void PickCore(int mode)
        {
            var ed = doc.Editor;
            var add = new List<SheetItem>();
            {
                try
                {
                    if (mode == 0)
                    {
                        var po = new PromptSelectionOptions { MessageForAdding = "\nPick các khung tên cần in (pick từng cái = thứ tự in), Enter để xong: " };
                        var r = ed.GetSelection(po, new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "INSERT") }));
                        if (r.Status == PromptStatus.OK)
                        {
                            foreach (var id in r.Value.GetObjectIds()) { var it = FromBlock(id); if (it != null) add.Add(it); }
                            bool byPick = r.Value.Cast<SelectedObject>().All(o => o.SelectionMethod == SelectionMethod.PickPoint);
                            if (!byPick) add = DanhSoEngine.Sort(add, ds.Order);
                        }
                    }
                    else if (mode == 1)
                    {
                        var peo = new PromptEntityOptions("\nPick 1 khung tên mẫu (lấy mọi khung cùng tên): ");
                        peo.SetRejectMessage("\nPhải chọn block."); peo.AddAllowedClass(typeof(BlockReference), false);
                        var r = ed.GetEntity(peo);
                        if (r.Status == PromptStatus.OK)
                        {
                            string nm;
                            ObjectId space;
                            using (var tr = db.TransactionManager.StartTransaction())
                            {
                                var br = (BlockReference)tr.GetObject(r.ObjectId, OpenMode.ForRead);
                                nm = DanhSoEngine.EffectiveName(tr, br); space = br.OwnerId;
                                tr.Commit();
                            }
                            // tên có ký tự đại diện * ? # @ . ~ [ ] thì lọc theo đúng tên
                            add = DanhSoEngine.FindFrames(db, space, nm, null)
                                .Where(i => { using (var tr = db.TransactionManager.StartTransaction()) { var b = tr.GetObject(i.FrameId, OpenMode.ForRead) as BlockReference; var ok = b != null && DanhSoEngine.EffectiveName(tr, b).Equals(nm, StringComparison.OrdinalIgnoreCase); tr.Commit(); return ok; } })
                                .ToList();
                            add = DanhSoEngine.Sort(add, ds.Order);
                        }
                    }
                    else if (mode == 3)
                    {
                        if (Items.Count == 0) { AcApp.ShowAlertDialog("Hãy chọn các khung cần in trước (tìm theo tên block, Layout hoặc tự pick), rồi mới chia nhóm theo tên dự án."); return; }
                        var po = new PromptNestedEntityOptions("\nPick chữ TÊN DỰ ÁN trong khung tên của 1 tờ: ");
                        var r = ed.GetNestedEntity(po);
                        if (r.Status != PromptStatus.OK) return;
                        string sample = "";
                        using (var tr = db.TransactionManager.StartTransaction())
                        {
                            var ent = tr.GetObject(r.ObjectId, OpenMode.ForRead) as Entity;
                            projTag = null; projUV = null;
                            if (ent is AttributeReference ar) { projTag = ar.Tag; sample = DanhSoEngine.Clean(ar.TextString); }
                            else if (ent is DBText || ent is MText)
                            {
                                sample = DanhSoEngine.PlainText(ent);
                                var p = r.PickedPoint.TransformBy(ed.CurrentUserCoordinateSystem);
                                var host = Items.FirstOrDefault(i => p.X >= i.Min.X && p.X <= i.Max.X && p.Y >= i.Min.Y && p.Y <= i.Max.Y && i.W > 0 && i.H > 0);
                                if (host == null) { tr.Commit(); AcApp.ShowAlertDialog("Chữ vừa pick không nằm trong khung nào của danh sách in."); return; }
                                projUV = new Point2d((p.X - host.Min.X) / host.W, (p.Y - host.Min.Y) / host.H);
                            }
                            else { tr.Commit(); AcApp.ShowAlertDialog("Hãy pick vào chữ (TEXT / MTEXT / thuộc tính) tên dự án."); return; }
                            tr.Commit();
                        }
                        var map = DanhSoEngine.ReadProject(db, Items, projTag, projUV);
                        foreach (var kv in map) if (kv.Value != "") kv.Key.Group = kv.Value;
                        Items = Items.GroupBy(InEngine.GroupOf).SelectMany(g => g).ToList();
                        if (rbPick.Checked) { picked.Clear(); picked.AddRange(Items); Items = picked; }
                        var sum = Items.GroupBy(InEngine.GroupOf).Select(g => $"• {g.Key}: {g.Count()} tờ").ToList();
                        if (!rbGroup.Checked && rbGroup.Enabled) rbGroup.Checked = true;
                        FixOut();
                        Fill();
                        AcApp.ShowAlertDialog($"Tên dự án mẫu: {sample}\nĐã chia {sum.Count} nhóm (mỗi nhóm 1 file PDF):\n" + string.Join("\n", sum));
                        return;
                    }
                    else
                    {
                        while (true)
                        {
                            var a = ed.GetPoint("\nGóc thứ nhất vùng in (Enter để xong): ");
                            if (a.Status != PromptStatus.OK) break;
                            var b = ed.GetCorner("\nGóc đối diện: ", a.Value);
                            if (b.Status != PromptStatus.OK) break;
                            var ucs = ed.CurrentUserCoordinateSystem;
                            Point3d p = a.Value.TransformBy(ucs), q = b.Value.TransformBy(ucs);
                            var it = new SheetItem
                            {
                                SpaceId = db.CurrentSpaceId, Handle = "",
                                Min = new Point3d(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), 0), Max = new Point3d(Math.Max(p.X, q.X), Math.Max(p.Y, q.Y), 0),
                                Name = "Vùng " + (picked.Count + add.Count + 1), Info = "Vùng 2 góc"
                            };
                            using (var tr = db.TransactionManager.StartTransaction())
                            {
                                it.SpaceName = DanhSoEngine.SpaceName(tr, (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead));
                                tr.Commit();
                            }
                            if (it.W > 0 && it.H > 0) { add.Add(it); ed.WriteMessage($"\nĐã thêm {it.Name}."); }
                        }
                    }
                }
                catch (Exception ex) { ed.WriteMessage("\nVXTINPDF: " + ex.Message); }
            }
            // số / tên bản vẽ lấy theo thiết lập đánh số (thuộc tính hoặc text liên kết)
            var blocks = add.Where(i => !i.FrameId.IsNull).ToList();
            if (blocks.Count > 0) try { DanhSoEngine.ReadNumbers(db, blocks, ds); } catch { }
            var proj = (projTag != null || projUV != null) ? DanhSoEngine.ReadProject(db, add, projTag, projUV) : null;
            foreach (var it in add)
            {
                if (picked.Any(x => !x.FrameId.IsNull && x.FrameId == it.FrameId)) continue;
                if (it.Name == "" && it.Number == "") it.Name = it.Info;
                it.Group = proj != null && proj.TryGetValue(it, out var pj) && pj != "" ? pj : tbGroup.Text.Trim();
                picked.Add(it);
            }
            loading = true; rbPick.Checked = true; loading = false;
            Items = picked;
            Fill();
        }

        /// <summary>
        /// Hộp thoại không chặn (modeless): vẫn thao tác được trên AutoCAD khi đang mở.
        /// Các việc cần lệnh AutoCAD (pick, xem trước, in) chạy trong ngữ cảnh lệnh, ẩn hộp thoại trong lúc chạy.
        /// </summary>
        private void InCmd(Action a)
        {
            if (AcApp.DocumentManager.MdiActiveDocument != doc)
            {
                MessageBox.Show(this, "Hãy chuyển về bản vẽ \"" + Path.GetFileName(doc.Name) + "\" rồi thử lại.", "VXT");
                return;
            }
            Hide();
            try
            {
                AcApp.DocumentManager.ExecuteInCommandContextAsync(_ =>
                {
                    try { a(); }
                    catch (Exception ex) { AcApp.ShowAlertDialog("VXT: " + ex.Message); }
                    finally { try { Show(); Activate(); } catch { } }
                    return System.Threading.Tasks.Task.CompletedTask;
                }, null);
            }
            catch (Exception ex)
            {
                Show();
                MessageBox.Show(this, "Hãy kết thúc lệnh AutoCAD đang chạy (bấm Esc) rồi thử lại.\n" + ex.Message, "VXT");
            }
        }

        private SheetItem FromBlock(ObjectId id)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                if (br == null) return null;
                Extents3d e;
                try { e = br.GeometricExtents; } catch { return null; }
                if (e.MaxPoint.X - e.MinPoint.X <= 0 || e.MaxPoint.Y - e.MinPoint.Y <= 0) return null;
                var btr = (BlockTableRecord)tr.GetObject(br.OwnerId, OpenMode.ForRead);
                var it = new SheetItem
                {
                    FrameId = id, SpaceId = br.OwnerId, SpaceName = DanhSoEngine.SpaceName(tr, btr), Handle = br.Handle.ToString(),
                    Min = e.MinPoint, Max = e.MaxPoint, Info = DanhSoEngine.EffectiveName(tr, br)
                };
                tr.Commit();
                return it;
            }
        }

        private void NewGroup()
        {
            var used = new HashSet<string>(Items.Select(InEngine.GroupOf), StringComparer.OrdinalIgnoreCase);
            used.Add(tbGroup.Text.Trim());
            int k = 1;
            while (used.Contains("Nhóm " + k)) k++;
            tbGroup.Text = "Nhóm " + k;
            tbGroup.Focus(); tbGroup.SelectAll();
            if (!rbGroup.Checked && rbGroup.Enabled) rbGroup.Checked = true;
        }

        private void SetGroup()
        {
            string g = tbGroup.Text.Trim();
            var rows = grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Index).ToList();
            if (rows.Count == 0 && grid.CurrentCell != null) rows.Add(grid.CurrentCell.RowIndex);
            foreach (var i in rows) if (i >= 0 && i < Items.Count) Items[i].Group = g;
            if (rows.Count > 0 && !rbGroup.Checked && rbGroup.Enabled) rbGroup.Checked = true;
            Fill();
        }

        private void RemoveRow()
        {
            int i = grid.CurrentCell?.RowIndex ?? -1;
            if (i < 0 || i >= Items.Count) return;
            var it = Items[i];
            Items.RemoveAt(i);
            if (!ReferenceEquals(Items, picked)) picked.Remove(it);
            Fill();
        }

        private void MoveRow(int d)
        {
            int i = grid.CurrentCell?.RowIndex ?? -1, j = i + d;
            if (i < 0 || j < 0 || j >= Items.Count) return;
            (Items[i], Items[j]) = (Items[j], Items[i]);
            Fill();
            grid.CurrentCell = grid.Rows[j].Cells[2];
        }

        private void FixOut()
        {
            string t = tbOut.Text.Trim();
            if ((rbSplit.Checked || rbGroup.Checked) && t.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) tbOut.Text = Path.GetDirectoryName(t);
            else if (rbMerge.Checked && !t.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                tbOut.Text = Path.Combine(t, Path.GetFileNameWithoutExtension(doc.Name) + ".pdf");
        }

        private void ChooseOut()
        {
            if (rbMerge.Checked)
                using (var d = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = Path.GetFileName(tbOut.Text), InitialDirectory = SafeDir(Path.GetDirectoryName(tbOut.Text)) })
                { if (d.ShowDialog(this) == DialogResult.OK) tbOut.Text = d.FileName; }
            else
                using (var d = new FolderBrowserDialog { SelectedPath = SafeDir(tbOut.Text) })
                { if (d.ShowDialog(this) == DialogResult.OK) tbOut.Text = d.SelectedPath; }
        }

        private static string SafeDir(string d) => !string.IsNullOrEmpty(d) && Directory.Exists(d) ? d : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        /// <summary>Đọc thiết lập từ hộp thoại; false nếu chưa đủ.</summary>
        private bool ReadSettings(bool forPlot)
        {
            if (Items.Count(i => i.Use) == 0) { MessageBox.Show(this, "Chưa chọn bản vẽ nào để in.", "VXT"); return false; }
            if (cbDevice.SelectedItem == null) { MessageBox.Show(this, "Chưa chọn máy in.", "VXT"); return false; }
            S.Device = (string)cbDevice.SelectedItem;
            S.Media = cbMedia.SelectedIndex >= 0 ? media[cbMedia.SelectedIndex].Key : "";
            S.StyleSheet = cbCtb.SelectedIndex > 0 ? (string)cbCtb.SelectedItem : "";
            S.ToFile = InEngine.IsPdf(S.Device);
            S.Merge = rbMerge.Checked;
            S.ByGroup = rbGroup.Checked;
            S.OutPath = tbOut.Text.Trim();
            if (S.ToFile && forPlot)
            {
                try
                {
                    if (S.Merge)
                    {
                        if (!S.OutPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) S.OutPath += ".pdf";
                        Directory.CreateDirectory(Path.GetDirectoryName(S.OutPath));
                        if (File.Exists(S.OutPath) &&
                            MessageBox.Show(this, "File PDF đã có, ghi đè?", "VXT", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
                    }
                    else Directory.CreateDirectory(S.OutPath);
                }
                catch (Exception ex) { MessageBox.Show(this, "Đường dẫn không hợp lệ: " + ex.Message, "VXT"); return false; }
            }
            return true;
        }

        // việc chờ chạy bằng lệnh AutoCAD thật (VXTINPDF_RUN): in / xem trước ổn định hơn chạy trực tiếp từ hộp thoại không chặn
        internal static Action Pending;

        private void RunAsCommand(Action a)
        {
            if (AcApp.DocumentManager.MdiActiveDocument != doc)
            {
                MessageBox.Show(this, "Hãy chuyển về bản vẽ \"" + Path.GetFileName(doc.Name) + "\" rồi thử lại.", "VXT");
                return;
            }
            Pending = () =>
            {
                try { a(); }
                catch (Exception ex) { AcApp.ShowAlertDialog("VXT: " + ex.Message); }
                finally { try { Show(); Activate(); } catch { } }
            };
            Hide();
            doc.SendStringToExecute("\u0003\u0003_VXTINPDF_RUN ", true, false, false);
        }

        private void Go()
        {
            if (!ReadSettings(true)) return;
            RunAsCommand(DoPlot);
        }

        private void DoPlot()
        {
            string msg;
            try { msg = InEngine.Plot(doc, Items, S); }
            catch (Exception ex) { msg = "Lỗi khi in: " + ex.Message; }
            doc.Editor.WriteMessage("\n" + msg);
            AcApp.ShowAlertDialog(msg);
        }

        /// <summary>Xem trước: bắt đầu từ tờ đang chọn; bấm In trong cửa sổ xem trước thì in luôn cả danh sách.</summary>
        private void PreviewSheets()
        {
            if (!ReadSettings(false)) return;
            var use = Items.Where(i => i.Use).ToList();
            int row = grid.CurrentCell?.RowIndex ?? 0;
            int start = row >= 0 && row < Items.Count && Items[row].Use ? use.IndexOf(Items[row]) : 0;
            RunAsCommand(() =>
            {
                bool plot = InEngine.Preview(doc, Items, S, Math.Max(0, start), out var err);
                if (err != null) AcApp.ShowAlertDialog("Xem trước: " + err);
                else if (plot && ReadSettings(true)) DoPlot();
            });
        }
    }
}
