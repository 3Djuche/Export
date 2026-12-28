using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RRay.Export
{
    // The window's previews: the picture saved in a file, and a body's shape for the 3D viewer.
    public sealed partial class AddIn
    {
        // The preview SolidWorks saved in the file, as a PNG. Unsaved and virtual documents have none.
        private object Preview(Session current, string key)
        {
            string cached;
            if (key != null && current.Previews.TryGetValue(key, out cached))
                return new { type = "preview", key, image = cached };
            Row row;
            DrawingRow drawing;
            string image = "";
            string previewPath = null, previewConfiguration = "";
            if (key != null && current.Rows.TryGetValue(key, out row) && !row.Virtual && File.Exists(row.Path))
            {
                previewPath = row.Path;
                previewConfiguration = row.Configuration;
            }
            else if (key != null && current.Drawings.TryGetValue(key, out drawing) && File.Exists(drawing.Path)) previewPath = drawing.Path;
            if (previewPath != null)
            {
                string bitmap = Path.Combine(Path.GetTempPath(), "rray-export-preview-" + Guid.NewGuid().ToString("N") + ".bmp");
                try
                {
                    if (app.GetPreviewBitmapFile(previewPath, previewConfiguration, bitmap) && File.Exists(bitmap))
                    {
                        using (var picture = System.Drawing.Image.FromFile(bitmap))
                        using (var stream = new MemoryStream())
                        {
                            picture.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                            image = Convert.ToBase64String(stream.ToArray());
                        }
                    }
                }
                catch (Exception) { image = ""; }
                finally { try { if (File.Exists(bitmap)) File.Delete(bitmap); } catch (Exception) { } }
            }
            if (key != null) current.Previews[key] = image;
            return new { type = "preview", key, image };
        }

        // A body on its own, for the window's 3D viewer: its triangles, grouped by SolidWorks face, with its colors.
        // The part is switched to the row's configuration to find the body, then back.
        private object BodyPreview(Session current, string key, string item)
        {
            Row row;
            if (key == null || !current.Rows.TryGetValue(key, out row) || !(row.Model is IPartDoc))
                return new { type = "preview", key, item, image = "" };
            var mesh = new MeshData();
            var model = row.Model;
            string active = ActiveConfiguration(model);
            try
            {
                if (Activate(model, row.Configuration))
                {
                    var body = FindBody(model, (IPartDoc)model, item);
                    mesh = PreviewMesh(body, AppearanceColor(model, "MaterialPropertyValues"));
                }
            }
            catch (Exception) { mesh = new MeshData(); }
            finally { SwitchBack(current, model, active); }
            return new {
                type = "preview", key, item, image = "", mesh = mesh.Points, meshFaces = mesh.Faces, meshColors = mesh.FaceColors,
                color = mesh.BodyColor
            };
        }

        // Tessellated geometry for the viewer, as Auto Cut List sends it.
        private sealed class MeshData
        {
            public float[] Points = new float[0];
            // Triangles per SolidWorks face, in order, so the viewer can draw real model edges.
            public int[] Faces = new int[0];
            // Red, green, blue (0 to 1) for each face in Faces; empty when SolidWorks reports no colors.
            public double[] FaceColors = new double[0];
            public double[] BodyColor;
        }

        private static MeshData PreviewMesh(IBody2 body, double[] partColor)
        {
            var mesh = new MeshData();
            if (body == null) return mesh;
            try
            {
                var points = new List<float>();
                var counts = new List<int>();
                var colors = new List<double>();
                bool painted = false;
                mesh.BodyColor = AppearanceColor(body, "MaterialPropertyValues2") ?? partColor;
                var faces = body.GetFaces() as object[];
                if (faces == null) return mesh;
                foreach (var item in faces)
                {
                    var face = item as IFace2;
                    if (face == null) continue;
                    var triangles = face.GetTessTriangles(true) as float[];
                    if (triangles == null || triangles.Length % 9 != 0) continue;
                    points.AddRange(triangles);
                    counts.Add(triangles.Length / 9);
                    var own = AppearanceColor(face, "MaterialPropertyValues");
                    painted |= own != null;
                    colors.AddRange(own ?? mesh.BodyColor ?? new[] { -1.0, -1.0, -1.0 });
                }
                mesh.Points = points.ToArray();
                mesh.Faces = counts.ToArray();
                // Per-face colors only when a face has its own; otherwise the body color covers every face.
                if (painted && mesh.BodyColor != null) mesh.FaceColors = colors.ToArray();
                else if (painted) mesh.FaceColors = colors.Select(value => value < 0 ? 0.7 : value).ToArray();
                return mesh;
            }
            catch (COMException) { return new MeshData(); }
        }

        // A display color from SolidWorks' material property values (red, green, blue, ... each 0 to 1), read
        // late bound so a SolidWorks version without the property simply has no color. Null when none is set.
        private static double[] AppearanceColor(object target, string property)
        {
            if (target == null) return null;
            try
            {
                var values = target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null) as double[];
                if (values == null || values.Length < 3) return null;
                for (int i = 0; i < 3; i++)
                    if (Double.IsNaN(values[i]) || values[i] < 0 || values[i] > 1) return null;
                return new[] { values[0], values[1], values[2] };
            }
            catch (Exception) { return null; }
        }
    }
}
