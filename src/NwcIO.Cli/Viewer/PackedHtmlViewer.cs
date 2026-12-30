using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IOScene;
using IOViewer.Exporters;
using NwcIO.Scene;

namespace NwcIO.Cli;

internal static class PackedHtmlViewer
{
    private const int BufferSize = 128 * 1024;
    private const int PropertyBlockSize = 4096;

    internal static void Save(string path, SceneDocument scene, bool automaticDetail, NwcSceneResult? review = null)
    {
        string output = Path.GetFullPath(path);
        string stem = Path.Combine(Path.GetDirectoryName(output)!, $".nwcio-viewer-{Guid.NewGuid():N}");
        string temporary = stem + ".tmp";
        try
        {
            using (var html = new FileStream(stem + ".source", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, BufferSize, FileOptions.SequentialScan | FileOptions.DeleteOnClose))
            {
                HtmlViewerExporter.Export(scene, html, new HtmlViewerOptions
                {
                    Title = Path.GetFileNameWithoutExtension(path),
                    IncludeProperties = false,
                });
                html.Position = 0;
                using var packed = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, BufferSize, FileOptions.SequentialScan);
                Pack(html, packed, scene, automaticDetail, review);
            }
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void Pack(Stream html, Stream output, SceneDocument scene, bool automaticDetail, NwcSceneResult? review)
    {
        var input = new HtmlSections(html);
        input.CopyUntil("<script id=\"ioviewer-meta\" type=\"application/json\">"u8, output);
        Compress(output, "meta", gzip =>
        {
            input.CopyUntil("\"truncated\":"u8, gzip);
            gzip.Write("\"truncated\":"u8);
            Span<byte> status = stackalloc byte[4];
            input.ReadExactly(status);
            if (!status.SequenceEqual("null"u8))
            {
                throw new InvalidDataException("The HTML renderer exceeded its geometry capacity.");
            }
            gzip.Write(status);
            input.CopyUntil("</script>"u8, gzip);
        });
        input.CopyUntil("<script id=\"ioviewer-bin\" type=\"application/octet-stream\">"u8, Stream.Null);
        Compress(output, "bin", gzip =>
        {
            using var decode = new FromBase64Transform(FromBase64TransformMode.DoNotIgnoreWhiteSpaces);
            using var binary = new CryptoStream(gzip, decode, CryptoStreamMode.Write, leaveOpen: true);
            input.CopyUntil("</script>"u8, binary);
            binary.FlushFinalBlock();
        });

        WriteProperties(scene, output);
        if (scene.Viewpoints.Count > 0)
        {
            WriteViewOptics(scene, output, review);
        }
        if (review is { InitiallyHiddenElementIds.Count: > 0 })
        {
            Compress(output, "initial-hidden", stream => JsonSerializer.Serialize(stream, review.InitiallyHiddenElementIds));
        }
        input.CopyUntil("<script>"u8, Stream.Null);
        using var source = new MemoryStream();
        input.CopyUntil("</script>"u8, source);
        string viewer = Encoding.UTF8.GetString(source.GetBuffer(), 0, checked((int)source.Length));
        // IOViewer 0.4.6 has no injection API for standalone data. Keep this adapter pinned
        // to that template and fail the export if a future bundle changes an entry point.
        viewer = ReplaceEntry(viewer, "function yh(i=document,e){",
            "function yh(i=document,e){if(window.nwcioViewerData)return window.nwcioViewerData.meta;");
        viewer = ReplaceEntry(viewer, "function xf(i){",
            "function xf(i){if(i.nwcioBytes)return{bytes:i.nwcioBytes,canonical:false};");
        viewer = ReplaceEntry(viewer, """props(c){return l??(l=JSON.parse(yf(i,"ioviewer-props"))),l[c]??null}""",
            "props(c){return null},loadProperties(c,h){return window.nwcioViewerData.properties(t.elements[c].id,h)}");
        bool hasAppearance = review?.ViewpointReviews.Values.Any(view => view.AppearanceOverrides is not null) == true;
        bool hasHidden = review?.ViewpointReviews.Values.Any(view => view.HiddenElementIds is not null) == true;
        if (hasAppearance || hasHidden)
        {
            viewer = EnableReviewState(viewer, hasAppearance);
        }
        if (review is { InitiallyHiddenElementIds.Count: > 0 })
        {
            viewer = EnableInitialVisibility(viewer);
        }
        if (scene.Viewpoints.Any(view => HasClip(view.Camera)))
        {
            viewer = EnableViewClip(viewer);
        }
        output.Write("""<script type="application/octet-stream" id="nwcio-viewer">"""u8);
        output.Write(Encoding.UTF8.GetBytes(viewer));
        output.Write("</script>"u8);

        output.Write("\n<!--\n"u8);
        using (var notices = typeof(PackedHtmlViewer).Assembly.GetManifestResourceStream("NwcIO.Cli.Viewer.IOViewer-NOTICES.txt")
            ?? throw new InvalidOperationException("Missing HTML viewer notices."))
        {
            notices.CopyTo(output);
        }
        output.Write("-->\n"u8);

        if (automaticDetail)
        {
            output.Write("""<span id="nwcio-auto-detail" hidden></span>"""u8);
        }
        output.Write("<script>"u8);
        using var bootstrap = typeof(PackedHtmlViewer).Assembly.GetManifestResourceStream("NwcIO.Cli.Viewer.bootstrap.js")
            ?? throw new InvalidOperationException("Missing HTML viewer bootstrap.");
        bootstrap.CopyTo(output);
        output.Write("</script>"u8);
        input.CopyRemainingTo(output);
    }

    private static string ReplaceEntry(string bundle, string entry, string replacement)
    {
        int start = bundle.IndexOf(entry, StringComparison.Ordinal);
        if (start < 0 || bundle.IndexOf(entry, start + entry.Length, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidDataException("The IOViewer bundle does not match the compact HTML adapter.");
        }
        return string.Concat(bundle.AsSpan(0, start), replacement.AsSpan(), bundle.AsSpan(start + entry.Length));
    }

    private static string EnableReviewState(string viewer, bool appearance)
    {
        viewer = ReplaceEntry(viewer, "function d(E){E.sections!=null&&s.restore(E.sections)",
            "function d(E){if(E.nwcHidden!=null)window.nwcioViewerData.applyHidden(n,E.nwcHidden);" +
            "if(E.nwcAppearance!=null)window.nwcioViewerData.applyAppearance(n,E.nwcAppearance);E.sections!=null&&s.restore(E.sections)");
        if (!appearance)
        {
            return viewer;
        }
        // 0 is hidden, 254 and 255 are IOViewer's existing tint and base colors. Use 1..253 for authored opacity.
        viewer = ReplaceEntry(viewer, "_shownAlpha(e){return this._meta.familyTypes&&this._colorOverride(e)?254:255}",
            "_shownAlpha(e){return this.nwcAlpha?.get(e)??(this._meta.familyTypes&&this._colorOverride(e)?254:255)}");
        viewer = ReplaceEntry(viewer, "s[t*4+3]=n,this._markDirty(t);let r=this._units[this._slotUnit[t]];r.shown+=n?1:-1",
            "let before=s[t*4+3];s[t*4+3]=n,this._markDirty(t);let r=this._units[this._slotUnit[t]];r.shown+=Number(n!==0)-Number(before!==0)");
        viewer = ReplaceEntry(viewer, "if (state.a < 0.5) gl_Position", "if (state.a == 0.0) gl_Position");
        const string hide = "if ( state.a < 0.5 ) gl_Position";
        viewer = ReplaceEntry(viewer, "#ifndef IO_NO_HIDE_BRANCH\n" + hide, "#ifndef IO_NO_HIDE_BRANCH\nif ( state.a == 0.0 ) gl_Position");
        viewer = ReplaceEntry(viewer, "  " + hide, "  if ( state.a == 0.0 ) gl_Position");
        viewer = ReplaceEntry(viewer, "slotState:{value:null}},this._load(e)", "slotState:{value:null},nwcSceneOpacity:{value:1}},this._load(e)");
        viewer = ReplaceEntry(viewer, "let t=e.opacity*this._opacity,n=t<1;for(let s of[e.material,e.wire])",
            "let t=e.opacity*this._opacity,n=t<1||!!this.nwcBlend?.has(e);this.slotUniforms.nwcSceneOpacity.value=this._opacity;for(let s of[e.material,e.wire])");
        viewer = ReplaceEntry(viewer, "varying vec3 vTint;\n// Octahedral", "varying vec3 vTint;\nvarying float vNwcOpacity;\n// Octahedral");
        viewer = ReplaceEntry(viewer, "vTint = state.rgb;${ky}",
            "vTint = state.rgb; vNwcOpacity = state.a < 0.994 ? clamp((state.a * 255.0 - 1.0) / 252.0, 0.0, 1.0) : -1.0;${ky}");
        viewer = ReplaceEntry(viewer, "varying vec3 vTint;${Gf}", "varying vec3 vTint; varying float vNwcOpacity; uniform float nwcSceneOpacity;${Gf}");
        return ReplaceEntry(viewer, "diffuseColor.rgb *= vTint;",
            "if (vNwcOpacity >= 0.0) { diffuseColor.rgb = vTint; diffuseColor.a = vNwcOpacity * nwcSceneOpacity; } else { diffuseColor.rgb *= vTint; }");
    }

    private static string EnableInitialVisibility(string viewer) =>
        ReplaceEntry(viewer, "te.resize(),te.fitBox(v(),!1);let Ke=Am(",
            "te.resize(),window.nwcioViewerData?.applyInitialVisibility?.(f),te.fitBox(v(),!1);let Ke=Am(");

    private static string EnableViewClip(string viewer)
    {
        viewer = ReplaceEntry(viewer,
            "resetCameraStyle(){this._perspective.fov=this._defaultFov,this.camera.up.set(0,0,1)}",
            "resetCameraStyle(){this.nwcClip=null,this._perspective.fov=this._defaultFov,this.camera.up.set(0,0,1)}");
        viewer = ReplaceEntry(viewer,
            "fitBox(e,t=!0){if(e.isEmpty())return;",
            "fitBox(e,t=!0){if(e.isEmpty())return;this.nwcClip=null;");
        viewer = ReplaceEntry(viewer,
            "restoreViewCamera({position:e,target:t,up:n,fov:s,orthographicHeight:r}){let o=new P(...e),a=new P(...t);if(this.resetCameraStyle(),!n){",
            // A zero near plane is valid only for the orthographic projection, which restoreViewCamera has already set.
            "restoreViewCamera({position:e,target:t,up:n,fov:s,orthographicHeight:r,near:ns,far:fs}){let o=new P(...e),a=new P(...t);if(this.resetCameraStyle(),this.nwcClip=Number.isFinite(ns)&&Number.isFinite(fs)&&(ns>0||ns===0&&this.camera.isOrthographicCamera)&&fs>ns?{near:ns,far:fs}:null,!n){");
        return ReplaceEntry(viewer,
            "let s=this._rangeSphere();if(s){let r=s.center.clone().sub(e.position),o=new P(0,0,-1).applyQuaternion(e.quaternion);e.far=Math.max(1e-6,(r.length()+s.radius)*mp);let a=r.dot(o)-s.radius;e.near=Math.max(a*.95,Math.min(Hh,e.far/2))}e.updateProjectionMatrix()",
            "let s=this._rangeSphere();if(this.nwcClip)e.near=this.nwcClip.near,e.far=this.nwcClip.far;else if(s){let r=s.center.clone().sub(e.position),o=new P(0,0,-1).applyQuaternion(e.quaternion);e.far=Math.max(1e-6,(r.length()+s.radius)*mp);let a=r.dot(o)-s.radius;e.near=Math.max(a*.95,Math.min(Hh,e.far/2))}e.updateProjectionMatrix()");
    }

    private static void WriteProperties(SceneDocument scene, Stream output)
    {
        var elements = scene.Elements.Where(e => e.PropertySetIds.Count > 0).ToArray();
        var usedSets = elements.SelectMany(e => e.PropertySetIds).ToHashSet();
        foreach (var block in elements.GroupBy(e => e.Id / PropertyBlockSize))
        {
            WritePropertyBlock(output, string.Create(CultureInfo.InvariantCulture, $"elements-{block.Key}"), json =>
            {
                foreach (var element in block)
                {
                    json.WritePropertyName(element.Id.ToString(CultureInfo.InvariantCulture));
                    json.WriteStartArray();
                    foreach (int id in element.PropertySetIds)
                    {
                        json.WriteNumberValue(id);
                    }
                    json.WriteEndArray();
                }
            });
        }

        foreach (var block in scene.PropertySets.Where(s => usedSets.Contains(s.Id)).GroupBy(s => s.Id / PropertyBlockSize))
        {
            WritePropertyBlock(output, string.Create(CultureInfo.InvariantCulture, $"sets-{block.Key}"), json =>
            {
                foreach (var set in block)
                {
                    json.WritePropertyName(set.Id.ToString(CultureInfo.InvariantCulture));
                    json.WriteStartArray();
                    json.WriteStringValue(set.Name);
                    json.WriteStartArray();
                    foreach (var property in set.Properties)
                    {
                        json.WriteStartArray();
                        json.WriteStringValue(property.Name);
                        json.WriteStringValue(property.Value.Text);
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                    json.WriteEndArray();
                }
            });
        }
    }

    // IOViewer's regular saved-view metadata carries position, target and projection.
    // Ship the remaining optics in its existing authored-camera format.
    private static void WriteViewOptics(SceneDocument scene, Stream output, NwcSceneResult? result) =>
        Compress(output, "view-optics", stream =>
        {
            using var json = new Utf8JsonWriter(stream);
            json.WriteStartArray();
            foreach (var viewpoint in scene.Viewpoints)
            {
                var camera = viewpoint.Camera;
                json.WriteStartObject();
                json.WriteStartArray("up");
                json.WriteNumberValue(camera.Up.X);
                json.WriteNumberValue(camera.Up.Y);
                json.WriteNumberValue(camera.Up.Z);
                json.WriteEndArray();
                if (camera.Projection == SceneProjection.Orthographic)
                {
                    double height = 2 * (camera.Target - camera.Position).Length * Math.Tan(camera.FieldOfView / 2);
                    if (double.IsFinite(height) && height > 0)
                    {
                        json.WriteNumber("orthographicHeight", height);
                    }
                }
                else
                {
                    json.WriteNumber("fov", camera.FieldOfView * 180.0 / Math.PI);
                }
                if (HasClip(camera))
                {
                    json.WriteNumber("near", camera.NearDistance);
                    json.WriteNumber("far", camera.FarDistance);
                }
                if (result?.ViewpointReviews.TryGetValue(viewpoint, out var review) == true)
                {
                    WriteViewReview(json, review, scene);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        });

    // A perspective camera needs a positive near plane; an orthographic one may start at zero.
    private static bool HasClip(SceneCamera camera) =>
        double.IsFinite(camera.NearDistance) && double.IsFinite(camera.FarDistance) &&
        (camera.NearDistance > 0 || camera.NearDistance == 0 && camera.Projection == SceneProjection.Orthographic) &&
        camera.FarDistance > camera.NearDistance;

    private static void WriteViewReview(Utf8JsonWriter json, NwcSceneViewpointReview review, SceneDocument scene)
    {
        var source = review.Source;
        double scale = review.MetresPerUnit;
        if (source.HasSectionState || source.SectionPlanes.Count > 0 || source.SectionBox is not null)
        {
            json.WriteStartObject("sections");
            json.WriteStartArray("planes");
            if (source.SectionBox is not { IsEnabled: true })
            {
                foreach (var plane in source.SectionPlanes.Where(plane => plane.IsEnabled).Take(6))
                {
                    json.WriteStartObject();
                    json.WriteString("axis", "custom");
                    WriteVector(json, "normal", plane.Normal.Normalize());
                    json.WriteNumber("offset", plane.Distance * scale);
                    json.WriteBoolean("flipped", true);
                    json.WriteEndObject();
                }
            }
            json.WriteEndArray();
            if (source.SectionBox is { IsEnabled: true } box && !box.Bounds.IsEmpty)
            {
                json.WriteStartObject("box");
                WriteVector(json, "min", box.Bounds.Min * scale);
                WriteVector(json, "max", box.Bounds.Max * scale);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        if (review.HiddenElementIds is { } hidden)
        {
            json.WritePropertyName("hiddenIds");
            JsonSerializer.Serialize(json, hidden);
            long? sourceModel = review.SourceModelId;
            if (sourceModel is null && hidden.Count > 0)
            {
                long first = hidden[0];
                sourceModel = scene.Elements.FirstOrDefault(element => element.Id == first)?.ModelId;
            }
            if (sourceModel is null && scene.Models.Count == 1)
            {
                sourceModel = scene.Models[0].Id;
            }
            if (sourceModel is { } modelId)
            {
                json.WriteNumber("hiddenModelId", modelId);
                if (review.LastSourceModelId is long last && last > modelId)
                {
                    json.WriteNumber("lastHiddenModelId", last);
                }
            }
        }
        if (review.AppearanceOverrides is { } appearance)
        {
            json.WriteStartArray("appearance");
            foreach (var (id, color) in appearance)
            {
                json.WriteStartArray();
                json.WriteNumberValue(id);
                json.WriteNumberValue((color.RByte << 16) | (color.GByte << 8) | color.BByte);
                json.WriteNumberValue(color.A);
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
    }

    private static void WriteVector(Utf8JsonWriter json, string name, NwcIO.Model.Vector3d vector)
    {
        json.WriteStartArray(name);
        json.WriteNumberValue(vector.X);
        json.WriteNumberValue(vector.Y);
        json.WriteNumberValue(vector.Z);
        json.WriteEndArray();
    }

    private static void WritePropertyBlock(Stream output, string name, Action<Utf8JsonWriter> write) =>
        Compress(output, name, stream =>
        {
            using var json = new Utf8JsonWriter(stream);
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        });

    private static void Compress(Stream output, string label, Action<Stream> write)
    {
        using var packets = new Base85Packets(output, label);
        using var gzip = new GZipStream(packets, CompressionLevel.Optimal, leaveOpen: true);
        write(gzip);
    }

    // The IOViewer exporter streams each data block. Delimiters can straddle any read,
    // and neither the input JSON nor the base64 representation needs to fit in one array.
    private sealed class HtmlSections(Stream source)
    {
        private readonly byte[] _buffer = new byte[BufferSize];
        private int _start;
        private int _end;

        public void CopyUntil(ReadOnlySpan<byte> marker, Stream destination)
        {
            while (true)
            {
                var available = _buffer.AsSpan(_start, _end - _start);
                int index = available.IndexOf(marker);
                if (index >= 0)
                {
                    destination.Write(available[..index]);
                    _start += index + marker.Length;
                    return;
                }

                int take = Math.Max(0, available.Length - marker.Length + 1);
                destination.Write(available[..take]);
                available[take..].CopyTo(_buffer);
                _end = available.Length - take;
                _start = 0;
                int read = source.Read(_buffer.AsSpan(_end));
                if (read == 0)
                {
                    throw new InvalidDataException("Missing data block in the IOViewer template.");
                }
                _end += read;
            }
        }

        public void ReadExactly(Span<byte> destination)
        {
            int buffered = Math.Min(_end - _start, destination.Length);
            _buffer.AsSpan(_start, buffered).CopyTo(destination);
            _start += buffered;
            source.ReadExactly(destination[buffered..]);
        }

        public void CopyRemainingTo(Stream destination)
        {
            destination.Write(_buffer.AsSpan(_start, _end - _start));
            source.CopyTo(destination);
        }
    }

    private sealed class Base85Packets(Stream output, string label) : Stream
    {
        private const int PacketSize = 64 * 1024;
        // Printable and free of HTML/script delimiters. bootstrap.js uses the same alphabet.
        private static ReadOnlySpan<byte> Alphabet =>
            "!#$%()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|"u8;

        private readonly byte[] _packet = ArrayPool<byte>.Shared.Rent(PacketSize);
        private readonly byte[] _encoded = ArrayPool<byte>.Shared.Rent(PacketSize / 4 * 5);
        private int _length;
        private bool _disposed;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            while (!buffer.IsEmpty)
            {
                int count = Math.Min(buffer.Length, PacketSize - _length);
                buffer[..count].CopyTo(_packet.AsSpan(_length));
                _length += count;
                buffer = buffer[count..];
                if (_length == PacketSize)
                {
                    WritePacket();
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        private void WritePacket()
        {
            if (_length == 0)
            {
                return;
            }

            int padded = (_length + 3) & ~3;
            _packet.AsSpan(_length, padded - _length).Clear();
            int written = 0;
            var alphabet = Alphabet;
            for (int offset = 0; offset < padded; offset += 4)
            {
                uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_packet.AsSpan(offset, 4));
                for (int digit = written + 4; digit >= written; digit--)
                {
                    _encoded[digit] = alphabet[(int)(value % 85)];
                    value /= 85;
                }
                written += 5;
            }

            string header = string.Create(CultureInfo.InvariantCulture,
                $"<script type=\"application/octet-stream\" data-nwcio=\"{label}\" data-bytes=\"{_length}\">");
            output.Write(Encoding.UTF8.GetBytes(header));
            output.Write(_encoded.AsSpan(0, written));
            output.Write("</script>\n"u8);
            _length = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                try
                {
                    WritePacket();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(_packet);
                    ArrayPool<byte>.Shared.Return(_encoded);
                }
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
