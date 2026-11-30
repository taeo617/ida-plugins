using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace IDA.Bambu
{
    public static class Split
    {
        // 판보다 큰 닫힌 솔리드를 판에 들어가게 자름. 자른 면마다 맞춤 핀 구멍(Ø4.2, 양쪽 6mm)을 뚫을 수 있음.
        // frame: 서포트가 가장 적은 방향으로 눕힌 상태 (그 상태의 X·Y·Z로 자름)
        public static List<Brep> ToFit(Brep src, Transform frame, double limXY, double limZ, bool pins, double mm, double tol, List<string> log, double gapMm = 0.3)
        {
            var g = src.DuplicateBrep();
            g.Transform(frame);
            var bb = g.GetBoundingBox(true);
            var size = bb.Diagonal;
            double margin = 2 * mm;
            var cuts = new List<double>[3] { new List<double>(), new List<double>(), new List<double>() };
            double[] lim = { limXY, limXY, limZ };
            double[] lo = { bb.Min.X, bb.Min.Y, bb.Min.Z };
            double[] len = { size.X, size.Y, size.Z };
            for (int ax = 0; ax < 3; ax++)
            {
                if (len[ax] <= lim[ax]) continue;
                int n = (int)Math.Ceiling(len[ax] / (lim[ax] - margin));
                for (int k = 1; k < n; k++) cuts[ax].Add(lo[ax] + len[ax] * k / n);
            }
            if (cuts.All(c => c.Count == 0)) return new List<Brep> { g };

            // 얇은 판(두께 8mm 미만)을 판 방향으로 자르면 핀이 안 들어감 → 퍼즐(도브테일) 이음
            bool thin = size.Z < 8 * mm;
            var tabs = new List<(int ax, double pos, double v)>();
            if (pins && thin)
                for (int ax = 0; ax < 2; ax++)
                    foreach (var pos in cuts[ax])
                        foreach (var v in TabSpots(g, ax, pos, cuts, bb, mm, tol)) tabs.Add((ax, pos, v));

            // 핀 구멍 자리: 자르기 전에 단면 가운데를 구해 두고, 자른 뒤 양쪽 조각에 구멍을 뚫음
            // (자르기 전에는 원기둥이 솔리드 안에 갇혀 있어서 빼기가 안 됨)
            var pinCyls = new List<Brep>();
            if (pins)
            {
                for (int ax = 0; ax < 3; ax++)
                    if (!(thin && ax < 2))
                    foreach (var pos in cuts[ax])
                    {
                        var normal = ax == 0 ? Vector3d.XAxis : ax == 1 ? Vector3d.YAxis : Vector3d.ZAxis;
                        var origin = new Point3d(ax == 0 ? pos : 0, ax == 1 ? pos : 0, ax == 2 ? pos : 0);
                        foreach (var c in PinPoints(g, new Plane(origin, normal), mm, tol))
                            pinCyls.Add(new Cylinder(new Circle(new Plane(c - normal * 6 * mm, normal), 2.1 * mm), 12 * mm).ToBrep(true, true));
                    }
            }

            // 자른 위치로 나눈 상자들과 겹치는 부분 = 조각
            var edges = new List<double>[3];
            double[] hi = { bb.Max.X, bb.Max.Y, bb.Max.Z };
            for (int ax = 0; ax < 3; ax++)
            {
                edges[ax] = new List<double> { lo[ax] - 1 };
                edges[ax].AddRange(cuts[ax]);
                edges[ax].Add(hi[ax] + 1);
            }
            var pieces = new List<Brep>();
            for (int i = 0; i + 1 < edges[0].Count; i++)
                for (int j = 0; j + 1 < edges[1].Count; j++)
                    for (int k = 0; k + 1 < edges[2].Count; k++)
                    {
                        var box = new BoundingBox(edges[0][i], edges[1][j], edges[2][k], edges[0][i + 1], edges[1][j + 1], edges[2][k + 1]);
                        var res = Brep.CreateBooleanIntersection(g, box.ToBrep(), tol);
                        if (res != null) pieces.AddRange(res.Where(r => r != null && r.IsValid));
                    }
            if (tabs.Count > 0)
            {
                int ok = 0;
                foreach (var t in tabs) if (AddTab(g, pieces, t.ax, t.pos, t.v, bb, mm, tol, gapMm)) ok++;
                log.Add(ok > 0 ? $"    자른 면에 퍼즐 이음 {ok}개 (틈 사방 {gapMm:0.##}mm — 끼운 뒤 순간접착제로 고정, 빡빡하거나 헐거우면 Clearance로 조절)"
                               : "    퍼즐 이음을 만들지 못했어요 → 자른 면은 접착(CA·에폭시) 권장");
            }
            else if (pins && thin && cuts[0].Count + cuts[1].Count > 0)
                log.Add("    자른 면이 짧아 퍼즐 이음을 넣지 못했어요 → 자른 면은 접착(CA·에폭시) 권장");
            if (pins && pinCyls.Count > 0 || pins && !thin)
            {
                int made = 0;
                foreach (var cyl in pinCyls)
                {
                    bool any = false;
                    var cb = cyl.GetBoundingBox(true);
                    for (int i = 0; i < pieces.Count; i++)
                    {
                        if (!BoundingBox.Intersection(cb, pieces[i].GetBoundingBox(true)).IsValid) continue;
                        var diff = Brep.CreateBooleanDifference(pieces[i], cyl, tol);
                        if (diff != null && diff.Length == 1) { pieces[i] = diff[0]; any = true; }
                    }
                    if (any) made++;
                }
                log.Add(made > 0 ? $"    자른 면에 맞춤 핀 구멍 {made}쌍 (Ø4.2mm, 양쪽 6mm씩 — Ø4mm 핀이나 필라멘트 토막으로 맞춤)" : "    자른 면이 좁아 핀 구멍은 넣지 않았어요");
            }
            return pieces;
        }

        // ---------- 퍼즐(도브테일) 이음
        // 탭 크기: 목 8mm, 머리 13mm, 길이 9mm. 홈은 사방 gapMm(기본 0.3mm) 넉넉하게.
        const double Neck = 8, Head = 13, Depth = 9;

        // ax 축(0=X, 1=Y) 자리 pos에서 u=자르는 축, v=자른 선 방향
        static Point3d P(int ax, double u, double v, double z) => ax == 0 ? new Point3d(u, v, z) : new Point3d(v, u, z);

        // 자른 선 위 탭 자리: 단면 구간마다 50mm에 하나(최대 3개), 다른 자른 선·바깥과 떨어지고 탭이 전부 재료 안일 때만
        static IEnumerable<double> TabSpots(Brep g, int ax, double pos, List<double>[] cuts, BoundingBox bb, double mm, double tol)
        {
            var normal = ax == 0 ? Vector3d.XAxis : Vector3d.YAxis;
            var plane = new Plane(P(ax, pos, 0, 0), normal);
            if (!Intersection.BrepPlane(g, plane, tol, out Curve[] crvs, out _) || crvs == null) yield break;
            double zMid = (bb.Min.Z + bb.Max.Z) / 2;
            int other = 1 - ax;
            foreach (var c in Curve.JoinCurves(crvs, tol * 10))
            {
                var cb = c.GetBoundingBox(true);
                double v0 = other == 0 ? cb.Min.X : cb.Min.Y, v1 = other == 0 ? cb.Max.X : cb.Max.Y;
                double len = v1 - v0;
                if (len < (Head + 10) * mm) continue;
                int k = Math.Max(1, Math.Min(3, (int)(len / (50 * mm))));
                for (int j = 0; j < k; j++)
                {
                    double v = v0 + len * (j + 0.5) / k;
                    if (cuts[other].Any(o => Math.Abs(o - v) < (Head / 2 + 8) * mm)) continue;  // 다른 자른 선과 겹치면 건너뜀
                    // 탭 머리 모서리·목·반대쪽 홈 자리가 모두 재료 안이어야 함
                    var probe = new[]
                    {
                        P(ax, pos + (Depth + 2) * mm, v - (Head / 2 + 2) * mm, zMid), P(ax, pos + (Depth + 2) * mm, v + (Head / 2 + 2) * mm, zMid),
                        P(ax, pos + 0.5 * mm, v - (Neck / 2 + 2) * mm, zMid), P(ax, pos + 0.5 * mm, v + (Neck / 2 + 2) * mm, zMid),
                        P(ax, pos - 2 * mm, v, zMid),
                    };
                    if (probe.All(p => g.IsPointInside(p, tol, false))) yield return v;
                }
            }
        }

        // 도브테일 기둥 (두께 방향 Z로 관통). grow = 사방으로 키울 양(홈용)
        static Brep TabSolid(int ax, double pos, double v, BoundingBox bb, double mm, double grow, double tol)
        {
            double n = Neck / 2 * mm, h = Head / 2 * mm, d = Depth * mm, back = 1 * mm;
            double z0 = bb.Min.Z - 1 * mm, height = bb.Diagonal.Z + 2 * mm;
            var pts = new[]
            {
                P(ax, pos - back, v - n, z0), P(ax, pos, v - n, z0), P(ax, pos + d, v - h, z0),
                P(ax, pos + d, v + h, z0), P(ax, pos, v + n, z0), P(ax, pos - back, v + n, z0), P(ax, pos - back, v - n, z0),
            };
            Curve crv = new PolylineCurve(pts);
            if (grow > 0)
            {
                // 홈 = 탭 윤곽을 사방(비스듬한 옆면 포함) 같은 거리만큼 바깥으로 키운 것
                var pl = new Plane(new Point3d(0, 0, z0), Vector3d.ZAxis);
                Curve grown = null; double area = 0;
                foreach (var sgn in new[] { 1.0, -1.0 })
                {
                    var offs = crv.Offset(pl, sgn * grow, tol * 0.1, CurveOffsetCornerStyle.Sharp);
                    if (offs == null || offs.Length != 1 || !offs[0].IsClosed) continue;
                    double a = AreaMassProperties.Compute(offs[0])?.Area ?? 0;
                    if (a > area) { area = a; grown = offs[0]; }
                }
                if (grown == null) return null;
                crv = grown;
            }
            var srf = Surface.CreateExtrusion(crv, new Vector3d(0, 0, height));
            var b = srf?.ToBrep()?.CapPlanarHoles(tol);
            if (b == null || !b.IsSolid) return null;
            if (b.SolidOrientation == BrepSolidOrientation.Inward) b.Flip();
            return b;
        }

        // pos 앞쪽(-) 조각에 탭을 붙이고, 뒤쪽(+) 조각에서 홈을 팜
        static bool AddTab(Brep g, List<Brep> pieces, int ax, double pos, double v, BoundingBox bb, double mm, double tol, double gapMm)
        {
            double zMid = (bb.Min.Z + bb.Max.Z) / 2;
            int minus = pieces.FindIndex(p => p.IsPointInside(P(ax, pos - 2 * mm, v, zMid), tol, false));
            int plus = pieces.FindIndex(p => p.IsPointInside(P(ax, pos + 2 * mm, v, zMid), tol, false));
            if (minus < 0 || plus < 0 || minus == plus) return false;
            var tab = TabSolid(ax, pos, v, bb, mm, 0, tol);
            var hole = TabSolid(ax, pos, v, bb, mm, gapMm * mm, tol);
            if (tab == null || hole == null) return false;
            var tabPart = Brep.CreateBooleanIntersection(g, tab, tol);
            if (tabPart == null || tabPart.Length != 1) return false;
            var cut = Brep.CreateBooleanDifference(pieces[plus], hole, tol);
            if (cut == null || cut.Length != 1) return false;
            var joined = Brep.CreateBooleanUnion(new[] { pieces[minus], tabPart[0] }, tol);
            if (joined == null || joined.Length != 1) return false;
            pieces[plus] = cut[0];
            pieces[minus] = joined[0];
            return true;
        }

        // 자른 면(단면)마다 가운데 한 점 — 벽에서 충분히 떨어진 경우만
        static IEnumerable<Point3d> PinPoints(Brep g, Plane plane, double mm, double tol)
        {
            if (!Intersection.BrepPlane(g, plane, tol, out Curve[] crvs, out _) || crvs == null) yield break;
            var loops = Curve.JoinCurves(crvs, tol * 10).Where(c => c.IsClosed && c.IsPlanar()).ToList();
            foreach (var c in loops)
            {
                var amp = AreaMassProperties.Compute(c);
                if (amp == null) continue;
                // 안쪽 구멍(다른 고리 안에 든 고리)은 건너뜀
                bool isHole = loops.Any(o => o != c && o.Contains(amp.Centroid, plane, tol) == PointContainment.Inside
                                                   && AreaMassProperties.Compute(o)?.Area > amp.Area);
                if (isHole) continue;
                var p = amp.Centroid;
                if (c.Contains(p, plane, tol) != PointContainment.Inside) continue;
                // 단면 안의 다른 구멍 고리에서도, 바깥 고리에서도 3.5mm 이상 떨어져야 함
                double clear = loops.Min(o => o.ClosestPoint(p, out double t) ? o.PointAt(t).DistanceTo(p) : 0);
                if (clear < 3.5 * mm) continue;
                yield return p;
            }
        }
    }
}
