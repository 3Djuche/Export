using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RRay.Export
{
    // One PDF of several (the drawings of an export, in assembly order), with a bookmark for each. Each file's objects
    // are read as they are (plain, or packed in compressed object streams), its pages found in order, and copied with
    // everything they use into a new file under fresh numbers. Nothing is redrawn, so the pages are exactly SolidWorks'.
    internal static class PdfCombine
    {
        private static readonly Encoding Bytes = Encoding.GetEncoding(28591);

        // ---------- What a PDF is made of ----------

        private abstract class Value { }
        // A number, true, false, null, or a string as written ((text) or <hex>).
        private sealed class Raw : Value { public string Text; public Raw(string text) { Text = text; } }
        private sealed class Name : Value { public string Text; public Name(string text) { Text = text; } }
        private sealed class Array : Value { public List<Value> Items = new List<Value>(); }
        private sealed class Dict : Value
        {
            public List<KeyValuePair<string, Value>> Entries = new List<KeyValuePair<string, Value>>();
            public Value Get(string key) { foreach (var entry in Entries) if (entry.Key == key) return entry.Value; return null; }
            public void Set(string key, Value value)
            {
                for (int i = 0; i < Entries.Count; i++)
                    if (Entries[i].Key == key) { Entries[i] = new KeyValuePair<string, Value>(key, value); return; }
                Entries.Add(new KeyValuePair<string, Value>(key, value));
            }
        }
        private sealed class Reference : Value { public int Number; public Reference(int number) { Number = number; } }
        private sealed class Stream : Value { public Dict Dict; public string Data; }

        // ---------- Reading ----------

        private sealed class Parser
        {
            private readonly string text;
            public int At;
            public Parser(string text, int at) { this.text = text; At = at; }

            private static bool Space(char c) { return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f' || c == '\0'; }
            private static bool Delimiter(char c) { return "()<>[]{}/%".IndexOf(c) >= 0; }

            public void SkipSpace()
            {
                while (At < text.Length)
                {
                    char c = text[At];
                    if (Space(c)) At++;
                    else if (c == '%') { while (At < text.Length && text[At] != '\r' && text[At] != '\n') At++; }
                    else break;
                }
            }

            private string Word()
            {
                int start = At;
                while (At < text.Length && !Space(text[At]) && !Delimiter(text[At])) At++;
                return text.Substring(start, At - start);
            }

            public string PeekWord()
            {
                int saved = At;
                SkipSpace();
                string word = Word();
                At = saved;
                return word;
            }

            public Value Parse()
            {
                SkipSpace();
                if (At >= text.Length) throw new FormatException("the file ends early");
                char c = text[At];
                if (c == '/') { At++; return new Name("/" + Word()); }
                if (c == '<' && At + 1 < text.Length && text[At + 1] == '<')
                {
                    At += 2;
                    var dict = new Dict();
                    while (true)
                    {
                        SkipSpace();
                        if (At + 1 < text.Length && text[At] == '>' && text[At + 1] == '>') { At += 2; break; }
                        if (At >= text.Length || text[At] != '/') throw new FormatException("a dictionary key is missing");
                        At++;
                        string key = "/" + Word();
                        dict.Set(key, Parse());
                    }
                    // A stream follows its dictionary.
                    int saved = At;
                    SkipSpace();
                    if (String.CompareOrdinal(text, At, "stream", 0, 6) == 0)
                    {
                        At += 6;
                        if (At < text.Length && text[At] == '\r') At++;
                        if (At < text.Length && text[At] == '\n') At++;
                        int start = At, length = -1;
                        var given = dict.Get("/Length") as Raw;
                        int known;
                        if (given != null && Int32.TryParse(given.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out known) &&
                            known >= 0 && start + known <= text.Length)
                        {
                            var after = new Parser(text, start + known);
                            after.SkipSpace();
                            if (String.CompareOrdinal(text, after.At, "endstream", 0, 9) == 0) { length = known; At = after.At + 9; }
                        }
                        if (length < 0)
                        {
                            int end = text.IndexOf("endstream", start, StringComparison.Ordinal);
                            if (end < 0) throw new FormatException("a stream doesn't end");
                            At = end + 9;
                            if (end > start && text[end - 1] == '\n') end--;
                            if (end > start && text[end - 1] == '\r') end--;
                            length = end - start;
                        }
                        return new Stream { Dict = dict, Data = text.Substring(start, length) };
                    }
                    At = saved;
                    return dict;
                }
                if (c == '<')
                {
                    int end = text.IndexOf('>', At);
                    if (end < 0) throw new FormatException("a string doesn't end");
                    var hex = new Raw(text.Substring(At, end - At + 1));
                    At = end + 1;
                    return hex;
                }
                if (c == '(')
                {
                    int start = At, depth = 0;
                    for (; At < text.Length; At++)
                    {
                        char d = text[At];
                        if (d == '\\') { At++; continue; }
                        if (d == '(') depth++;
                        else if (d == ')' && --depth == 0) { At++; break; }
                    }
                    return new Raw(text.Substring(start, At - start));
                }
                if (c == '[')
                {
                    At++;
                    var array = new Array();
                    while (true)
                    {
                        SkipSpace();
                        if (At < text.Length && text[At] == ']') { At++; break; }
                        array.Items.Add(Parse());
                    }
                    return array;
                }
                string word = Word();
                if (word.Length == 0) throw new FormatException("unexpected '" + c + "'");
                int number;
                if (Int32.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number >= 0)
                {
                    // "12 0 R" is a reference.
                    int saved = At;
                    SkipSpace();
                    string generation = Word();
                    int unused;
                    if (generation.Length > 0 && Int32.TryParse(generation, NumberStyles.Integer, CultureInfo.InvariantCulture, out unused))
                    {
                        SkipSpace();
                        if (At < text.Length && text[At] == 'R' && (At + 1 >= text.Length || Space(text[At + 1]) || Delimiter(text[At + 1])))
                        {
                            At++;
                            return new Reference(number);
                        }
                    }
                    At = saved;
                }
                return new Raw(word);
            }
        }

        private sealed class Source
        {
            public Dictionary<int, Value> Objects = new Dictionary<int, Value>();
            public Dict Trailer;
            public Value Resolve(Value value)
            {
                for (int hops = 0; hops < 32 && value is Reference; hops++)
                {
                    Value found;
                    value = Objects.TryGetValue(((Reference)value).Number, out found) ? found : null;
                }
                return value;
            }
        }

        private static readonly Regex ObjectStart = new Regex(@"(?<![0-9])(\d+)[ \t\r\n\f\0]+\d+[ \t\r\n\f\0]+obj(?![A-Za-z])", RegexOptions.CultureInvariant);
        private static readonly Regex TrailerStart = new Regex(@"trailer[ \t\r\n\f\0]*<<", RegexOptions.CultureInvariant);

        private static Source Load(string path)
        {
            string text = Bytes.GetString(File.ReadAllBytes(path));
            if (!text.StartsWith("%PDF", StringComparison.Ordinal)) throw new InvalidOperationException(Path.GetFileName(path) + " isn't a PDF.");
            var source = new Source();
            int trailerAt = -1;
            // Every object in the file, in order: a later one (an update) replaces an earlier one of the same number.
            for (var match = ObjectStart.Match(text); match.Success; )
            {
                var parser = new Parser(text, match.Index + match.Length);
                int next;
                try
                {
                    var value = parser.Parse();
                    source.Objects[Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] = value;
                    var stream = value as Stream;
                    var type = stream == null ? null : stream.Dict.Get("/Type") as Name;
                    // The last cross-reference that names the catalog (a linearized file's last one may not).
                    if (type != null && type.Text == "/XRef" && stream.Dict.Get("/Root") != null && match.Index > trailerAt)
                    { trailerAt = match.Index; source.Trailer = stream.Dict; }
                    next = parser.At;
                }
                catch (FormatException) { next = match.Index + match.Length; }
                match = ObjectStart.Match(text, Math.Min(next, text.Length));
            }
            for (var match = TrailerStart.Match(text); match.Success; match = match.NextMatch())
            {
                if (match.Index < trailerAt) continue;
                try
                {
                    var dict = new Parser(text, match.Index + 7).Parse() as Dict;
                    if (dict != null && dict.Get("/Root") != null) { trailerAt = match.Index; source.Trailer = dict; }
                }
                catch (FormatException) { }
            }
            if (source.Trailer == null || source.Trailer.Get("/Root") == null) throw new InvalidOperationException(Path.GetFileName(path) + " couldn't be read as a PDF.");
            if (source.Trailer.Get("/Encrypt") != null) throw new InvalidOperationException(Path.GetFileName(path) + " is protected, so it can't be combined.");
            // Objects packed in object streams, unless the file also has them plainly.
            foreach (var packed in source.Objects.Values.OfType<Stream>().Where(stream => {
                var type = stream.Dict.Get("/Type") as Name;
                return type != null && type.Text == "/ObjStm";
            }).ToList())
            {
                string data = Decode(packed, source);
                int count = Number(source.Resolve(packed.Dict.Get("/N"))), first = Number(source.Resolve(packed.Dict.Get("/First")));
                var header = new Parser(data, 0);
                var entries = new List<int[]>();
                for (int i = 0; i < count; i++)
                    entries.Add(new[] { Number(header.Parse()), Number(header.Parse()) });
                foreach (var entry in entries)
                    if (!source.Objects.ContainsKey(entry[0]))
                        source.Objects[entry[0]] = new Parser(data, first + entry[1]).Parse();
            }
            return source;
        }

        private static int Number(Value value)
        {
            var raw = value as Raw;
            double number;
            if (raw == null || !Double.TryParse(raw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                throw new FormatException("a number was expected");
            return (int)number;
        }

        // An object stream's contents: Flate (zlib) compressed, or not compressed at all.
        private static string Decode(Stream stream, Source source)
        {
            var filter = source.Resolve(stream.Dict.Get("/Filter"));
            var filters = filter is Array ? ((Array)filter).Items.Select(item => source.Resolve(item)).ToList() : filter == null ? new List<Value>() : new List<Value> { filter };
            string data = stream.Data;
            foreach (var one in filters)
            {
                var name = one as Name;
                if (name == null || (name.Text != "/FlateDecode" && name.Text != "/Fl"))
                    throw new InvalidOperationException("a PDF uses compression that can't be read here (" + (name == null ? "?" : name.Text) + ")");
                var bytes = Bytes.GetBytes(data);
                using (var input = new MemoryStream(bytes, 2, Math.Max(0, bytes.Length - 2)))
                using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    inflate.CopyTo(output);
                    data = Bytes.GetString(output.ToArray());
                }
            }
            if (source.Resolve(stream.Dict.Get("/DecodeParms")) != null && filters.Count > 0)
                throw new InvalidOperationException("a PDF uses a stream predictor that can't be read here");
            return data;
        }

        // The pages in order, each with what it takes from the page tree above it.
        private static readonly string[] Inherited = { "/Resources", "/MediaBox", "/CropBox", "/Rotate" };

        private static void Pages(Source source, Value node, Dictionary<string, Value> inherited, List<KeyValuePair<int, Dictionary<string, Value>>> pages,
            HashSet<int> pageTree, HashSet<int> seen, int number)
        {
            var dict = source.Resolve(node) as Dict;
            if (dict == null || (number >= 0 && !seen.Add(number))) return;
            var kids = source.Resolve(dict.Get("/Kids")) as Array;
            var type = dict.Get("/Type") as Name;
            if (kids != null || (type != null && type.Text == "/Pages"))
            {
                if (number >= 0) pageTree.Add(number);
                var here = new Dictionary<string, Value>(inherited);
                foreach (var key in Inherited) if (dict.Get(key) != null) here[key] = dict.Get(key);
                foreach (var kid in kids == null ? new List<Value>() : kids.Items)
                    Pages(source, kid, here, pages, pageTree, seen, kid is Reference ? ((Reference)kid).Number : -1);
                return;
            }
            if (number >= 0) pages.Add(new KeyValuePair<int, Dictionary<string, Value>>(number, inherited));
        }

        // ---------- Writing ----------

        // Combines `inputs` into `output`, a bookmark per file (`titles`). Returns each file's number of pages.
        internal static int[] Combine(IList<string> inputs, IList<string> titles, string output)
        {
            var sources = inputs.Select(Load).ToList();
            // 1 the catalog, 2 the page tree, 3 the bookmarks, then one per bookmark; then the files' objects.
            const int Catalog = 1, PageTree = 2, Outlines = 3;
            int nextNumber = 4 + sources.Count;
            var numbers = new Dictionary<long, int>();
            var waiting = new Queue<long>();
            Func<int, int, int> renumber = (file, old) => {
                long key = ((long)file << 32) | (uint)old;
                int number;
                if (!numbers.TryGetValue(key, out number)) { numbers[key] = number = nextNumber++; waiting.Enqueue(key); }
                return number;
            };
            var filePages = new List<List<KeyValuePair<int, Dictionary<string, Value>>>>();
            var pageTrees = new List<HashSet<int>>();
            var pageSets = new List<Dictionary<int, Dictionary<string, Value>>>();
            for (int f = 0; f < sources.Count; f++)
            {
                var catalog = sources[f].Resolve(sources[f].Trailer.Get("/Root")) as Dict;
                var root = catalog == null ? null : catalog.Get("/Pages");
                var pages = new List<KeyValuePair<int, Dictionary<string, Value>>>();
                var tree = new HashSet<int>();
                Pages(sources[f], root, new Dictionary<string, Value>(), pages, tree, new HashSet<int>(), root is Reference ? ((Reference)root).Number : -1);
                if (pages.Count == 0) throw new InvalidOperationException(Path.GetFileName(inputs[f]) + " has no pages.");
                filePages.Add(pages);
                pageTrees.Add(tree);
                pageSets.Add(pages.ToDictionary(page => page.Key, page => page.Value));
            }

            var body = new MemoryStream();
            var offsets = new SortedDictionary<int, long>();
            Action<string> write = piece => { var bytes = Bytes.GetBytes(piece); body.Write(bytes, 0, bytes.Length); };
            write("%PDF-1.7\n%âãÏÓ\n");
            Action<int, string> writeObject = (number, content) => {
                offsets[number] = body.Length;
                write(number + " 0 obj\n" + content + "\nendobj\n");
            };

            // Copies a value of file `f`, its references renumbered (the old page tree's nodes become the new one).
            Func<int, Value, string> copy = null;
            copy = (f, value) => {
                if (value == null) return "null";
                if (value is Raw) return ((Raw)value).Text;
                if (value is Name) return ((Name)value).Text;
                if (value is Reference)
                {
                    int old = ((Reference)value).Number;
                    if (pageTrees[f].Contains(old)) return PageTree + " 0 R";
                    return renumber(f, old) + " 0 R";
                }
                if (value is Array) return "[" + String.Join(" ", ((Array)value).Items.Select(item => copy(f, item))) + "]";
                if (value is Dict)
                    return "<<" + String.Concat(((Dict)value).Entries.Select(entry => entry.Key + " " + copy(f, entry.Value) + "\n")) + ">>";
                var stream = (Stream)value;
                var dict = new Dict();
                foreach (var entry in stream.Dict.Entries) if (entry.Key != "/Length") dict.Entries.Add(entry);
                dict.Set("/Length", new Raw(stream.Data.Length.ToString(CultureInfo.InvariantCulture)));
                return copy(f, dict) + "\nstream\n" + stream.Data + "\nendstream";
            };

            // The pages, under fresh numbers, then everything they use.
            var kids = new List<int>();
            var firstPages = new List<int>();
            for (int f = 0; f < sources.Count; f++)
            {
                firstPages.Add(renumber(f, filePages[f][0].Key));
                foreach (var page in filePages[f]) kids.Add(renumber(f, page.Key));
            }
            while (waiting.Count > 0)
            {
                long key = waiting.Dequeue();
                int f = (int)(key >> 32), old = (int)(uint)key;
                Value value;
                sources[f].Objects.TryGetValue(old, out value);
                Dictionary<string, Value> inherited;
                var dict = value as Dict;
                if (dict != null && pageSets[f].TryGetValue(old, out inherited))
                {
                    var page = new Dict();
                    foreach (var entry in dict.Entries) if (entry.Key != "/Parent") page.Entries.Add(entry);
                    foreach (var item in inherited) if (page.Get(item.Key) == null) page.Set(item.Key, item.Value);
                    page.Set("/Parent", new Raw(PageTree + " 0 R"));
                    writeObject(numbers[key], copy(f, page));
                }
                else writeObject(numbers[key], copy(f, value));
            }

            writeObject(Catalog, "<</Type /Catalog /Pages " + PageTree + " 0 R /Outlines " + Outlines + " 0 R /PageMode /UseOutlines>>");
            writeObject(PageTree, "<</Type /Pages /Count " + kids.Count + " /Kids [" + String.Join(" ", kids.Select(kid => kid + " 0 R")) + "]>>");
            int items = sources.Count;
            writeObject(Outlines, "<</Type /Outlines /First 4 0 R /Last " + (3 + items) + " 0 R /Count " + items + ">>");
            for (int i = 0; i < items; i++)
            {
                string title = i < titles.Count && !String.IsNullOrEmpty(titles[i]) ? titles[i] : Path.GetFileNameWithoutExtension(inputs[i]);
                writeObject(4 + i, "<</Title " + TextString(title) + " /Parent " + Outlines + " 0 R" +
                    (i > 0 ? " /Prev " + (3 + i) + " 0 R" : "") + (i < items - 1 ? " /Next " + (5 + i) + " 0 R" : "") +
                    " /Dest [" + firstPages[i] + " 0 R /Fit]>>");
            }

            long xref = body.Length;
            int size = nextNumber;
            var table = new StringBuilder("xref\n0 " + size + "\n0000000000 65535 f\r\n");
            for (int number = 1; number < size; number++)
            {
                long offset;
                table.Append(offsets.TryGetValue(number, out offset) ? offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n\r\n" : "0000000000 65535 f\r\n");
            }
            write(table.ToString());
            write("trailer\n<</Size " + size + " /Root " + Catalog + " 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
            string temporary = output + ".part";
            File.WriteAllBytes(temporary, body.ToArray());
            if (File.Exists(output)) File.Delete(output);
            File.Move(temporary, output);
            return filePages.Select(pages => pages.Count).ToArray();
        }

        // A bookmark's title: plain text as (text), anything else as UTF-16 with its byte-order mark.
        internal static string TextString(string text)
        {
            if (text.All(c => c >= 32 && c < 127))
                return "(" + text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ")";
            var hex = new StringBuilder("<FEFF");
            foreach (byte b in Encoding.BigEndianUnicode.GetBytes(text)) hex.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            return hex.Append(">").ToString();
        }

        // ---------- Watermarking ----------

        private static double FloatOf(Value value, double fallback)
        {
            var raw = value as Raw;
            double n;
            return raw != null && Double.TryParse(raw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : fallback;
        }

        private static string PdfAscii(string text)
        {
            var sb = new StringBuilder();
            foreach (char c in text ?? "")
            {
                if (c == '\\' || c == '(' || c == ')') { sb.Append('\\').Append(c); }
                else if (c >= 32 && c < 127) sb.Append(c);
                else if (c == '\u2014' || c == '\u2013') sb.Append('-');
                else if (c == '\u00B0') sb.Append(" deg");
                else sb.Append('?');
            }
            return sb.ToString();
        }

        // Stamps a light, semi-transparent diagonal watermark across every page of `path` in place,
        // without altering SolidWorks' original drawing content streams.
        internal static void Watermark(string path, string text)
        {
            string clean = (text ?? "").Trim();
            if (clean.Length == 0) return;
            var source = Load(path);
            var catalog = source.Resolve(source.Trailer.Get("/Root")) as Dict;
            var root = catalog == null ? null : catalog.Get("/Pages");
            var pages = new List<KeyValuePair<int, Dictionary<string, Value>>>();
            var pageTree = new HashSet<int>();
            Pages(source, root, new Dictionary<string, Value>(), pages, pageTree, new HashSet<int>(), root is Reference ? ((Reference)root).Number : -1);
            if (pages.Count == 0) throw new InvalidOperationException(Path.GetFileName(path) + " has no pages.");
            var pageMap = pages.ToDictionary(page => page.Key, page => page.Value);

            const int Catalog = 1, PageTree = 2, WmFont = 3, WmGState = 4;
            int nextNumber = 5;
            var numbers = new Dictionary<int, int>();
            var waiting = new Queue<int>();
            Func<int, int> renumber = old => {
                int number;
                if (!numbers.TryGetValue(old, out number)) { numbers[old] = number = nextNumber++; waiting.Enqueue(old); }
                return number;
            };

            var body = new MemoryStream();
            var offsets = new SortedDictionary<int, long>();
            Action<string> write = piece => { var bytes = Bytes.GetBytes(piece); body.Write(bytes, 0, bytes.Length); };
            write("%PDF-1.7\n%âãÏÓ\n");
            Action<int, string> writeObject = (number, content) => {
                offsets[number] = body.Length;
                write(number + " 0 obj\n" + content + "\nendobj\n");
            };

            Func<Value, string> copy = null;
            copy = value => {
                if (value == null) return "null";
                if (value is Raw) return ((Raw)value).Text;
                if (value is Name) return ((Name)value).Text;
                if (value is Reference)
                {
                    int old = ((Reference)value).Number;
                    if (pageTree.Contains(old)) return PageTree + " 0 R";
                    return renumber(old) + " 0 R";
                }
                if (value is Array) return "[" + String.Join(" ", ((Array)value).Items.Select(copy)) + "]";
                if (value is Dict)
                    return "<<" + String.Concat(((Dict)value).Entries.Select(entry => entry.Key + " " + copy(entry.Value) + "\n")) + ">>";
                var stream = (Stream)value;
                var dict = new Dict();
                foreach (var entry in stream.Dict.Entries) if (entry.Key != "/Length") dict.Entries.Add(entry);
                dict.Set("/Length", new Raw(stream.Data.Length.ToString(CultureInfo.InvariantCulture)));
                return copy(dict) + "\nstream\n" + stream.Data + "\nendstream";
            };

            var kids = new List<int>();
            foreach (var page in pages) kids.Add(renumber(page.Key));

            var wmStreams = new List<KeyValuePair<int, string>>();
            string ascii = PdfAscii(clean);

            while (waiting.Count > 0)
            {
                int old = waiting.Dequeue();
                Value value;
                source.Objects.TryGetValue(old, out value);
                Dictionary<string, Value> inherited;
                var dict = value as Dict;
                if (dict != null && pageMap.TryGetValue(old, out inherited))
                {
                    var page = new Dict();
                    foreach (var entry in dict.Entries) if (entry.Key != "/Parent") page.Entries.Add(entry);
                    foreach (var item in inherited) if (page.Get(item.Key) == null) page.Set(item.Key, item.Value);
                    page.Set("/Parent", new Raw(PageTree + " 0 R"));

                    // Page geometry from MediaBox.
                    double x0 = 0, y0 = 0, x1 = 792, y1 = 612;
                    var box = source.Resolve(page.Get("/MediaBox")) as Array;
                    if (box != null && box.Items.Count >= 4)
                    {
                        x0 = FloatOf(source.Resolve(box.Items[0]), 0);
                        y0 = FloatOf(source.Resolve(box.Items[1]), 0);
                        x1 = FloatOf(source.Resolve(box.Items[2]), 792);
                        y1 = FloatOf(source.Resolve(box.Items[3]), 612);
                    }
                    double w = Math.Max(72, Math.Abs(x1 - x0));
                    double h = Math.Max(72, Math.Abs(y1 - y0));
                    double cx = (x0 + x1) / 2.0, cy = (y0 + y1) / 2.0;
                    double diag = Math.Sqrt(w * w + h * h);
                    double rad = Math.Atan2(h, w);
                    double cos = Math.Cos(rad), sin = Math.Sin(rad);
                    double fontSize = Math.Max(18.0, Math.Min(96.0, (diag * 0.68) / Math.Max(6.0, clean.Length * 0.62)));
                    double textWidth = clean.Length * fontSize * 0.56;
                    double textHeight = fontSize * 0.72;
                    double tx = cx - (textWidth / 2.0) * cos + (textHeight / 2.0) * sin;
                    double ty = cy - (textWidth / 2.0) * sin - (textHeight / 2.0) * cos;

                    string overlay = String.Format(CultureInfo.InvariantCulture,
                        "q\n/GS_RRAY_WM gs\n0.35 0.35 0.35 rg\nBT\n/F_RRAY_WM {0:0.##} Tf\n{1:0.#####} {2:0.#####} {3:0.#####} {4:0.#####} {5:0.##} {6:0.##} Tm\n({7}) Tj\nET\nQ\n",
                        fontSize, cos, sin, -sin, cos, tx, ty, ascii);
                    int wmStreamNum = nextNumber++;
                    wmStreams.Add(new KeyValuePair<int, string>(wmStreamNum, overlay));

                    // Append overlay stream to page /Contents.
                    var existingContents = page.Get("/Contents");
                    var newContents = new Array();
                    if (existingContents is Array)
                    {
                        foreach (var item in ((Array)existingContents).Items) newContents.Items.Add(item);
                    }
                    else if (existingContents is Reference)
                    {
                        var resolvedContents = source.Resolve(existingContents) as Array;
                        if (resolvedContents != null)
                            foreach (var item in resolvedContents.Items) newContents.Items.Add(item);
                        else
                            newContents.Items.Add(existingContents);
                    }
                    newContents.Items.Add(new Raw(wmStreamNum + " 0 R"));
                    page.Set("/Contents", newContents);

                    // Clone /Resources so /F_RRAY_WM and /GS_RRAY_WM are available without mutating shared dicts.
                    var resSrc = source.Resolve(page.Get("/Resources")) as Dict;
                    var res = new Dict();
                    if (resSrc != null) foreach (var entry in resSrc.Entries) res.Entries.Add(entry);
                    var fontSrc = source.Resolve(res.Get("/Font")) as Dict;
                    var fonts = new Dict();
                    if (fontSrc != null) foreach (var entry in fontSrc.Entries) fonts.Entries.Add(entry);
                    fonts.Set("/F_RRAY_WM", new Raw(WmFont + " 0 R"));
                    res.Set("/Font", fonts);
                    var gsSrc = source.Resolve(res.Get("/ExtGState")) as Dict;
                    var gstates = new Dict();
                    if (gsSrc != null) foreach (var entry in gsSrc.Entries) gstates.Entries.Add(entry);
                    gstates.Set("/GS_RRAY_WM", new Raw(WmGState + " 0 R"));
                    res.Set("/ExtGState", gstates);
                    page.Set("/Resources", res);

                    writeObject(numbers[old], copy(page));
                }
                else writeObject(numbers[old], copy(value));
            }

            foreach (var wm in wmStreams)
            {
                writeObject(wm.Key, "<</Length " + wm.Value.Length.ToString(CultureInfo.InvariantCulture) + ">>\nstream\n" + wm.Value + "\nendstream");
            }
            writeObject(WmFont, "<</Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold>>");
            writeObject(WmGState, "<</Type /ExtGState /CA 0.18 /ca 0.18>>");
            writeObject(Catalog, "<</Type /Catalog /Pages " + PageTree + " 0 R>>");
            writeObject(PageTree, "<</Type /Pages /Count " + kids.Count + " /Kids [" + String.Join(" ", kids.Select(kid => kid + " 0 R")) + "]>>");

            long xref = body.Length;
            int size = nextNumber;
            var table = new StringBuilder("xref\n0 " + size + "\n0000000000 65535 f\r\n");
            for (int number = 1; number < size; number++)
            {
                long offset;
                table.Append(offsets.TryGetValue(number, out offset) ? offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n\r\n" : "0000000000 65535 f\r\n");
            }
            write(table.ToString());
            write("trailer\n<</Size " + size + " /Root " + Catalog + " 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
            string temporary = path + ".part";
            File.WriteAllBytes(temporary, body.ToArray());
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }
    }
}
