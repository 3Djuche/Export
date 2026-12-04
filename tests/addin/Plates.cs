// Plates and washers (with fake SolidWorks bodies), library folders and plate sizes.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    public sealed class FakeCurve { public bool Line = true; public bool Circle; public bool IsLine() { return Line; } public bool IsCircle() { return Circle; } }
    public sealed class FakeLoop { public object[] Edges; public object GetEdges() { return Edges; } }
    public sealed class FakeRoundEdge { public bool Round = true; public object GetCurve() { return new FakeCurve { Line = !Round, Circle = Round }; } }
    public sealed class FakeLoopFace { public object[] Loops; public object GetLoops() { return Loops; } }
    public sealed class FakeVertex { public double[] Point; public object GetPoint() { return Point; } }
    public sealed class FakeEdge
    {
        public FakeVertex Start, End;
        public object GetStartVertex() { return Start; }
        public object GetEndVertex() { return End; }
        public object GetCurve() { return new FakeCurve(); }
    }
    public sealed class FakeSurface
    {
        public double[] Parameters;
        public bool IsPlane() { return Parameters != null; }
        public object PlaneParams { get { return Parameters; } }
    }
    public sealed class FakeFace
    {
        public FakeSurface Surface; public double Area; public object[] Edges = new object[0]; public float[] Triangles;
        public object GetSurface() { return Surface; }
        public bool FaceInSurfaceSense() { return true; }
        public double GetArea() { return Area; }
        public object GetEdges() { return Edges; }
        public object GetTessTriangles(bool noConversion) { return Triangles; }
    }
    public sealed class FakeBody
    {
        public object[] Faces; public double Volume; public bool Sheet;
        public bool IsSheetMetal() { return Sheet; }
        public object GetFaces() { return Faces; }
        public object GetMassProperties(double density) { return new[] { 0.0, 0, 0, Volume, 0, 0 }; }
    }

    // A box `x` by `y` by `z`, lying on the XY plane: its top face has edges and a tessellation; the sides are planes too.
    static FakeBody Box(double x, double y, double z, double volume = double.NaN)
    {
        Func<double, double, double, FakeVertex> at = (a, b, c) => new FakeVertex { Point = new[] { a, b, c } };
        var corners = new[] { at(0, 0, z), at(x, 0, z), at(x, y, z), at(0, y, z) };
        var top = new FakeFace {
            Surface = new FakeSurface { Parameters = new[] { 0.0, 0, 1, 0, 0, z } }, Area = x * y,
            Edges = Enumerable.Range(0, 4).Select(i => (object)new FakeEdge { Start = corners[i], End = corners[(i + 1) % 4] }).ToArray(),
            Triangles = new[] { 0f, 0, (float)z, (float)x, 0, (float)z, (float)x, (float)y, (float)z, 0, 0, (float)z, (float)x, (float)y, (float)z, 0, (float)y, (float)z }
        };
        Func<double[], double, FakeFace> side = (parameters, area) => new FakeFace { Surface = new FakeSurface { Parameters = parameters }, Area = area };
        var faces = new object[] {
            top, side(new[] { 0.0, 0, -1, 0, 0, 0 }, x * y),
            side(new[] { 1.0, 0, 0, x, 0, 0 }, y * z), side(new[] { -1.0, 0, 0, 0, 0, 0 }, y * z),
            side(new[] { 0.0, 1, 0, 0, y, 0 }, x * z), side(new[] { 0.0, -1, 0, 0, 0, 0 }, x * z) };
        return new FakeBody { Faces = faces, Volume = double.IsNaN(volume) ? x * y * z : volume };
    }

    static void FindsPlates()
    {
        var plate = Call("Plate", Box(0.15, 0.1, 0.0125));
        True(plate != null, "a 150 x 100 x 12.5 mm plate");
        Equal(0.0125, (double)GetField(plate, "Thickness"), 1e-9);
        // The size comes from SolidWorks' tessellation, which is in single precision.
        Equal(0.15, (double)GetField(plate, "Length"), 1e-6);
        Equal(0.1, (double)GetField(plate, "Width"), 1e-6);
        var origin = (double[])GetField(plate, "Origin");
        Equal(0.0125, origin[2], 1e-9);
        // A long bar on its side reads the same way round: length the longer side.
        var bar = Call("Plate", Box(0.05, 0.9, 0.006));
        Equal(0.9, (double)GetField(bar, "Length"), 1e-6);
        True(Call("Plate", Box(0.05, 0.05, 0.05)) == null, "a cube isn't a plate");
        True(Call("Plate", Box(0.15, 0.1, 0.0125, 0.15 * 0.1 * 0.0125 * 0.8)) == null, "a body with a step or pocket isn't");
        var sheet = Box(0.15, 0.1, 0.0125); sheet.Sheet = true;
        True(Call("Plate", sheet) == null, "sheet metal has its own flat pattern");
    }

    static void FindsWashers()
    {
        Func<bool[][], object> face = loops => new FakeLoopFace {
            Loops = loops.Select(edges => (object)new FakeLoop { Edges = edges.Select(round => (object)new FakeRoundEdge { Round = round }).ToArray() }).ToArray() };
        Equal(true, Call("Washer", face(new[] { new[] { true }, new[] { true } })));
        Equal(true, Call("Washer", face(new[] { new[] { true, true }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { true }, new[] { true }, new[] { true }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { false, false, false, false }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { true } })));
    }

    static void LibraryFolders()
    {
        var folders = new List<string> { Path.Combine(Path.GetTempPath(), "Vendor") + Path.DirectorySeparatorChar, Path.Combine(Path.GetTempPath(), "Lib") };
        Equal(true, Call("InFolders", Path.Combine(Path.GetTempPath(), "Vendor", "McMaster", "91251A540.SLDPRT"), folders));
        Equal(true, Call("InFolders", Path.Combine(Path.GetTempPath(), "Lib", "Washer.sldprt"), folders));
        Equal(false, Call("InFolders", Path.Combine(Path.GetTempPath(), "Library", "Plate.sldprt"), folders));
        Equal(false, Call("InFolders", "", folders));
    }

    static void PlateLengths()
    {
        Equal("0.500", Call("FormatLength", 0.0127, 3, 3));
        Equal("12.70", Call("FormatLength", 0.0127, 0, 2));
        Equal("1.27", Call("FormatLength", 0.0127, 1, 2));
    }
}
