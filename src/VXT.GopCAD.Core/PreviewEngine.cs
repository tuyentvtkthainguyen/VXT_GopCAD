using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace VXT.GopCAD.Core
{
    /// <summary>Một bản vẽ trong hình xem trước: vị trí sau khi gộp và các nét vẽ giản lược.</summary>
    public class PreviewItem
    {
        public int Index;
        public string FilePath;
        public string Name;
        /// <summary>Khung bao bản vẽ, đã dời đúng chỗ như trong file gộp.</summary>
        public double MinX, MinY, MaxX, MaxY;
        public bool HasExtents;
        /// <summary>Các đường gấp khúc: x0,y0,x1,y1,... (đã dời).</summary>
        public List<double[]> Lines = new List<double[]>();
        /// <summary>Đã cắt bớt nét vì bản vẽ quá nặng (chỉ ảnh hưởng hình xem trước).</summary>
        public bool Truncated;
        public int EntityCount;
        public int LayoutCount;
        public string Units;
        public string Label;
        public double LabelX, LabelY, LabelH;
        public string Error;
        public List<string> Warnings = new List<string>();
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
    }

    /// <summary>
    /// Dựng hình xem trước kết quả gộp mà không tạo file: đọc từng file vào bộ nhớ (side-database,
    /// chỉ đọc), tính vị trí bằng đúng hàm xếp hàng của MergeEngine, rồi lấy nét vẽ giản lược.
    /// Không sửa file nguồn, không ghi gì ra đĩa.
    /// </summary>
    public static class PreviewEngine
    {
        /// <summary>Số điểm tối đa lấy cho mỗi file, đủ nhìn mà không làm chậm.</summary>
        public static int MaxPointsPerFile = 120000;

        public static List<PreviewItem> Build(MergeOptions o, Func<bool> isCancelled, Action<int, int, string> progress)
        {
            var list = new List<PreviewItem>();
            var st = new MergeEngine.PlaceState();
            for (int i = 0; i < o.Items.Count; i++)
            {
                if (isCancelled != null && isCancelled()) break;
                var it = o.Items[i];
                progress?.Invoke(i, o.Items.Count, Path.GetFileName(it.FilePath));
                var p = new PreviewItem
                {
                    Index = i + 1,
                    FilePath = it.FilePath,
                    Name = Path.GetFileName(it.FilePath)
                };
                try { One(it, o, st, p); }
                catch (Exception ex) { p.Error = ex.Message; }
                list.Add(p);
            }
            progress?.Invoke(o.Items.Count, o.Items.Count, "Xong.");
            return list;
        }

        private static void One(MergeItem it, MergeOptions o, MergeEngine.PlaceState st, PreviewItem p)
        {
            if (!File.Exists(it.FilePath)) throw new FileNotFoundException("Không tìm thấy file.");
            string baseName = Path.GetFileNameWithoutExtension(it.FilePath);
            using (var sdb = new Database(false, true))
            {
                sdb.ReadDwgFile(it.FilePath, FileOpenMode.OpenForReadAndAllShare, true, "");
                sdb.CloseInput(true);
                p.Units = sdb.Insunits.ToString();

                if (o.SheetToModel)
                {
                    // Chỉ biến đổi bản sao trong bộ nhớ, file gốc không bị sửa.
                    var r = new MergeResult();
                    SheetFlattener.Flatten(sdb, p.Name, r);
                    p.Warnings.AddRange(r.Warnings);
                }
                else if (o.Layouts != LayoutImportMode.KhongLay)
                {
                    var all = MergeEngine.GetSourceLayouts(sdb);
                    p.LayoutCount = o.Layouts == LayoutImportMode.LayoutDau
                        ? (all.Any(l => l.EntityCount > 0) ? 1 : 0)
                        : all.Count(l => l.EntityCount > 1);
                }

                MergeEngine.CollectModel(sdb, out ObjectIdCollection ids, out Extents3d? ext);
                p.EntityCount = ids.Count;
                if (!ext.HasValue) { p.Warnings.Add("Model trống (không có đối tượng nhìn thấy)."); return; }

                var e = ext.Value;
                double th = MergeEngine.LabelHeight(e);
                var disp = o.Placement == PlacementMode.XepHang ? MergeEngine.Place(st, o, e, th) : new Vector3d(0, 0, 0);

                p.HasExtents = true;
                p.MinX = e.MinPoint.X + disp.X; p.MinY = e.MinPoint.Y + disp.Y;
                p.MaxX = e.MaxPoint.X + disp.X; p.MaxY = e.MaxPoint.Y + disp.Y;
                if (o.Label)
                {
                    p.Label = string.IsNullOrWhiteSpace(it.Label) ? baseName : it.Label;
                    p.LabelX = p.MinX; p.LabelY = p.MinY - th * 2; p.LabelH = th;
                }

                using (var tr = sdb.TransactionManager.StartOpenCloseTransaction())
                {
                    var hidden = HiddenLayers(tr, sdb);
                    var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(sdb), OpenMode.ForRead);
                    int budget = MaxPointsPerFile;
                    Walk(tr, ms, Matrix3d.Displacement(disp), 0, hidden, p, ref budget);
                    tr.Commit();
                }
            }
        }

        private static HashSet<ObjectId> HiddenLayers(Transaction tr, Database db)
        {
            var set = new HashSet<ObjectId>();
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            foreach (ObjectId id in lt)
            {
                var l = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                if (l.IsOff || l.IsFrozen) set.Add(id);
            }
            return set;
        }

        private static void Walk(Transaction tr, BlockTableRecord btr, Matrix3d xf, int depth,
                                 HashSet<ObjectId> hidden, PreviewItem p, ref int budget)
        {
            foreach (ObjectId id in btr)
            {
                if (budget <= 0) { p.Truncated = true; return; }
                Entity ent;
                try { ent = tr.GetObject(id, OpenMode.ForRead) as Entity; } catch { continue; }
                if (ent == null || !ent.Visible || hidden.Contains(ent.LayerId)) continue;
                try { Add(tr, ent, xf, depth, hidden, p, ref budget); }
                catch { }
            }
        }

        private static void Add(Transaction tr, Entity ent, Matrix3d xf, int depth,
                                HashSet<ObjectId> hidden, PreviewItem p, ref int budget)
        {
            switch (ent)
            {
                case Line l:
                    Push(p, xf, ref budget, l.StartPoint, l.EndPoint);
                    return;
                case Polyline pl:
                {
                    var pts = new List<Point3d>();
                    int n = pl.NumberOfVertices, segs = pl.Closed ? n : n - 1;
                    for (int i = 0; i < n; i++)
                    {
                        pts.Add(pl.GetPoint3dAt(i));
                        if (i < segs && Math.Abs(pl.GetBulgeAt(i)) > 1e-9)
                            for (int k = 1; k < 8; k++) pts.Add(pl.GetPointAtParameter(i + k / 8.0));
                    }
                    if (pl.Closed && n > 1) pts.Add(pl.GetPoint3dAt(0));
                    Push(p, xf, ref budget, pts.ToArray());
                    return;
                }
                case BlockReference br when !(ent is Table):
                {
                    if (depth > 4) { Box(p, xf, ref budget, ent); return; }
                    var def = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                    if (def.IsFromExternalReference || def.IsFromOverlayReference) { Box(p, xf, ref budget, ent); return; }
                    Walk(tr, def, xf * br.BlockTransform, depth + 1, hidden, p, ref budget);
                    return;
                }
                case Dimension dim:
                {
                    if (dim.DimBlockId.IsNull || depth > 4) { Box(p, xf, ref budget, ent); return; }
                    var def = (BlockTableRecord)tr.GetObject(dim.DimBlockId, OpenMode.ForRead);
                    Walk(tr, def, xf, depth + 1, hidden, p, ref budget);
                    return;
                }
                case Curve c:
                {
                    // Cung, tròn, elip, spline, polyline 2D/3D: lấy điểm theo tham số
                    double a = c.StartParam, b = c.EndParam;
                    int n = c is Circle || c is Ellipse ? 36 : c is Spline ? 48 : c is Arc ? 18 : 24;
                    if (c is Polyline2d || c is Polyline3d) n = Math.Max(2, (int)Math.Round(b - a) * 4);
                    var pts = new Point3d[n + 1];
                    for (int k = 0; k <= n; k++) pts[k] = c.GetPointAtParameter(a + (b - a) * k / n);
                    Push(p, xf, ref budget, pts);
                    return;
                }
                case Hatch _:
                    return; // bỏ hatch cho nhẹ, nét biên thường đã có
                default:
                    // Chữ, bảng, solid, ...: vẽ khung bao mảnh
                    Box(p, xf, ref budget, ent);
                    return;
            }
        }

        private static void Box(PreviewItem p, Matrix3d xf, ref int budget, Entity ent)
        {
            Extents3d e;
            try { e = ent.GeometricExtents; } catch { return; }
            double x0 = e.MinPoint.X, y0 = e.MinPoint.Y, x1 = e.MaxPoint.X, y1 = e.MaxPoint.Y;
            Push(p, xf, ref budget,
                 new Point3d(x0, y0, 0), new Point3d(x1, y0, 0), new Point3d(x1, y1, 0),
                 new Point3d(x0, y1, 0), new Point3d(x0, y0, 0));
        }

        private static void Push(PreviewItem p, Matrix3d xf, ref int budget, params Point3d[] pts)
        {
            if (pts.Length < 2) return;
            var a = new double[pts.Length * 2];
            for (int i = 0; i < pts.Length; i++)
            {
                var q = pts[i].TransformBy(xf);
                a[2 * i] = q.X; a[2 * i + 1] = q.Y;
            }
            p.Lines.Add(a);
            budget -= pts.Length;
        }
    }
}
