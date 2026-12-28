using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Exports a JPEG (default, 4-8x smaller) or PNG screenshot of the full submarine or a local cropped region.
/// Keeps only GPU rendering/encoding on the main thread; file I/O, Base64 encoding, and JSON serialization
/// run asynchronously off the main thread.
/// </summary>
public sealed class EditorTakeScreenshotTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "width",
        "height",
        "format",
        "focusEntityIds",
        "bounds",
        "padding",
        "outputPath",
        "includeBase64Image",
        "preserveSelection",
        "coordinateSpace"
    };

    private static readonly string[] AllowedFormats = ["jpeg", "png"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "width": { "type": "integer", "minimum": 128, "maximum": 4096, "description": "Image width px (default 1280 full; auto 256..1280 cropped)." },
            "height": { "type": "integer", "minimum": 128, "maximum": 4096, "description": "Image height px (default 720 full; auto 256..960 cropped)." },
            "format": { "type": "string", "enum": ["jpeg", "png"], "default": "jpeg", "description": "Image encoding: jpeg (default, much smaller) or png." },
            "focusEntityIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 }, "minItems": 1, "maxItems": 200, "description": "Entity IDs to frame tightly (mutually exclusive with bounds)." },
            "bounds": {
              "type": "object",
              "properties": { "minX": { "type": "number" }, "maxX": { "type": "number" }, "minY": { "type": "number" }, "maxY": { "type": "number" } },
              "required": ["minX", "maxX", "minY", "maxY"],
              "additionalProperties": false
            },
            "padding": { "type": "number", "minimum": 0, "maximum": 2000, "default": 120 },
            "outputPath": { "type": "string" },
            "includeBase64Image": { "type": "boolean", "default": true },
            "preserveSelection": { "type": "boolean", "default": true },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<string?> _modDirProvider;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "editor_take_screenshot";
    public string Description => "Capture a full-submarine or cropped local-region JPEG/PNG screenshot in the Submarine Editor, save to disk, and optionally return inline image.";
    public JsonElement InputSchema => Schema;

    public EditorTakeScreenshotTool(
        IMainThreadDispatcher dispatcher,
        Func<string?> modDirProvider,
        Func<ModRuntimeConfig> configProvider,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _modDirProvider = modDirProvider ?? throw new ArgumentNullException(nameof(modDirProvider));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !TryGetOptionalIntInRange(argsObj, "width", 128, 4096, out var widthOpt, out err) ||
            !TryGetOptionalIntInRange(argsObj, "height", 128, 4096, out var heightOpt, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "format", "jpeg", AllowedFormats, out var format, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "focusEntityIds", false, 1, 200, out var focusEntityIds, out err) ||
            !JsonArgHelper.TryGetBounds(argsObj, "bounds", out var bounds, out err) ||
            !JsonArgHelper.TryGetOptionalFloatInRange(argsObj, "padding", 0f, 2000f, out var paddingOpt, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "outputPath", out var outputPath, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeBase64Image", true, out var includeBase64Image, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "preserveSelection", true, out var preserveSelection, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (focusEntityIds is { Count: > 0 } && bounds is not null)
        {
            return McpToolCallResult.Error("Specify either 'focusEntityIds' or 'bounds', not both.");
        }

        if (bounds is not null &&
            (!bounds.MinX.HasValue || !bounds.MaxX.HasValue || !bounds.MinY.HasValue || !bounds.MaxY.HasValue))
        {
            return McpToolCallResult.Error("Parameter 'bounds' requires all four fields: minX, maxX, minY, maxY.");
        }

        var padding = paddingOpt ?? 120f;

        // Main thread: GPU render & encode only (no disk I/O, no Base64, no JSON serialization)
        var (capture, error) = await _dispatcher.InvokeAsync(
            () => RenderOnMainThread(widthOpt, heightOpt, format, focusEntityIds, bounds, padding, outputPath, preserveSelection, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        if (error is not null || capture is null)
        {
            return McpToolCallResult.Error(error ?? "Failed to capture screenshot.");
        }

        // Background thread: asynchronous disk write, Base64 conversion, and JSON serialization
        try
        {
            var parentDir = Path.GetDirectoryName(capture.OutputPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }
            await File.WriteAllBytesAsync(capture.OutputPath, capture.ImageBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return McpToolCallResult.Error($"Screenshot rendered, but failed to save to '{capture.OutputPath}': {ex.Message}");
        }

        _logInfo($"editor_take_screenshot ({capture.Mode}, {capture.Format}): saved {capture.Width}x{capture.Height} ({capture.ImageBytes.Length} B) to '{capture.OutputPath}'.");

        var metadata = new
        {
            submarineName = capture.SubName,
            coordinateSpace = capture.CoordinateSpace,
            mode = capture.Mode,
            filePath = capture.OutputPath,
            width = capture.Width,
            height = capture.Height,
            byteSize = capture.ImageBytes.Length,
            captureBounds = capture.CaptureBounds,
            submarineDimensions = capture.SubmarineDimensions
        };

        return includeBase64Image
            ? McpToolCallResult.JsonWithImage(metadata, capture.ImageBytes, capture.MimeType)
            : McpToolCallResult.Json(metadata);
    }

    private (CapturedImage? Capture, string? Error) RenderOnMainThread(
        int? requestedWidth,
        int? requestedHeight,
        string format,
        List<ushort>? focusEntityIds,
        BoundsFilter? requestedBounds,
        float padding,
        string? requestedPath,
        bool preserveSelection,
        string coordinateSpace)
    {
        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        if (Screen.Selected is not SubEditorScreen editorScreen)
        {
            return (null, "Current screen is not SubEditorScreen.");
        }

        // Resolve optional crop region using O(1) FindEntityById (no full MapEntityList scan/sort)
        BoundsDto? nativeCropBounds = null;
        if (focusEntityIds is { Count: > 0 })
        {
            var minX = float.MaxValue;
            var maxX = float.MinValue;
            var minY = float.MaxValue;
            var maxY = float.MinValue;
            List<ushort>? notFound = null;
            var seen = new HashSet<ushort>(focusEntityIds.Count);

            for (var i = 0; i < focusEntityIds.Count; i++)
            {
                var id = focusEntityIds[i];
                if (!seen.Add(id)) continue;

                var e = SubEditorContext.FindEntityById(sub, id);
                if (e is null)
                {
                    notFound ??= [];
                    if (notFound.Count < 20) notFound.Add(id);
                    continue;
                }

                var b = SubEditorContext.ToBoundsDto(e.Rect);
                if (b.MinX < minX) minX = b.MinX;
                if (b.MaxX > maxX) maxX = b.MaxX;
                if (b.MinY < minY) minY = b.MinY;
                if (b.MaxY > maxY) maxY = b.MaxY;
            }

            if (notFound is { Count: > 0 })
            {
                return (null, $"focusEntityIds not found on current submarine: {string.Join(", ", notFound)}.");
            }

            nativeCropBounds = new BoundsDto(
                minX - padding,
                maxX + padding,
                minY - padding,
                maxY + padding);
        }
        else if (requestedBounds is not null)
        {
            var nativeFilter = mapper.ToNativeBoundsFilter(requestedBounds)!;
            nativeCropBounds = new BoundsDto(
                nativeFilter.MinX!.Value - padding,
                nativeFilter.MaxX!.Value + padding,
                nativeFilter.MinY!.Value - padding,
                nativeFilter.MaxY!.Value + padding);
        }

        var rawDims = sub.CalculateDimensions(onlyHulls: false);
        var hasSubDims = rawDims.Width > 0 && rawDims.Height > 0;
        var mappedDims = hasSubDims ? mapper.FromNativeRect(rawDims) : new RectDto(0, 0, 0, 0);

        int width;
        int height;
        var isCropped = nativeCropBounds.HasValue;
        if (isCropped)
        {
            var cropW = Math.Max(16f, nativeCropBounds!.Value.MaxX - nativeCropBounds.Value.MinX);
            var cropH = Math.Max(16f, nativeCropBounds.Value.MaxY - nativeCropBounds.Value.MinY);
            width = requestedWidth ?? Math.Clamp((int)MathF.Ceiling(cropW), 256, 1280);
            height = requestedHeight ?? Math.Clamp((int)MathF.Ceiling(cropH), 256, 960);
        }
        else
        {
            width = requestedWidth ?? 1280;
            height = requestedHeight ?? 720;
        }

        var useJpeg = string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase);
        var effectiveFormat = useJpeg ? "jpeg" : "png";
        var mimeType = useJpeg ? "image/jpeg" : "image/png";

        List<MapEntity>? previousSelection = null;
        if (preserveSelection && MapEntity.SelectedList is { Count: > 0 })
        {
            previousSelection = MapEntity.SelectedList.ToList();
        }

        byte[] imageBytes;
        try
        {
            using var ms = new MemoryStream(width * height / 4);
            if (isCropped)
            {
                RenderRegion(width, height, nativeCropBounds!.Value, useJpeg, ms);
            }
            else if (useJpeg && hasSubDims)
            {
                // Render full submarine via GPU RenderTarget + JPEG encoding for 4-8x smaller payload
                var fullBounds = SubEditorContext.ToBoundsDto(rawDims);
                var margin = MathF.Max(rawDims.Width, rawDims.Height) * 0.04f;
                var paddedFull = new BoundsDto(
                    fullBounds.MinX - margin,
                    fullBounds.MaxX + margin,
                    fullBounds.MinY - margin,
                    fullBounds.MaxY + margin);
                RenderRegion(width, height, paddedFull, useJpeg: true, ms);
            }
            else
            {
                effectiveFormat = "png";
                mimeType = "image/png";
                editorScreen.CreateImage(width, height, ms);
            }
            imageBytes = ms.ToArray();
        }
        catch (Exception ex)
        {
            return (null, $"Failed to render Submarine Editor screenshot: {ex.Message}");
        }
        finally
        {
            if (previousSelection is not null)
            {
                MapEntity.SelectedList.Clear();
                foreach (var entity in previousSelection)
                {
                    if (!entity.Removed) MapEntity.SelectedList.Add(entity);
                }
            }
        }

        var subName = string.IsNullOrWhiteSpace(sub.Info?.Name) ? "submarine" : sub.Info.Name;
        var resolvedPath = ResolveOutputPath(requestedPath, subName, effectiveFormat == "jpeg" ? ".jpg" : ".png");

        return (new CapturedImage(
            SubName: subName,
            CoordinateSpace: mapper.EffectiveSpace,
            Mode: isCropped ? "cropped" : "full",
            Format: effectiveFormat,
            MimeType: mimeType,
            OutputPath: resolvedPath,
            Width: width,
            Height: height,
            ImageBytes: imageBytes,
            CaptureBounds: isCropped ? mapper.FromNativeBounds(nativeCropBounds!.Value) : null,
            SubmarineDimensions: new RectDto(mappedDims.X, mappedDims.Y, mappedDims.Width, mappedDims.Height)), null);
    }

    private static void RenderRegion(int width, int height, BoundsDto nativeBounds, bool useJpeg, Stream outputStream)
    {
        MapEntity.SelectedList?.Clear();
        MapEntity.ClearHighlightedEntities();

        var gd = GameMain.Instance.GraphicsDevice;
        var prevScissor = gd.ScissorRectangle;

        var centerX = (nativeBounds.MinX + nativeBounds.MaxX) * 0.5f;
        var centerY = (nativeBounds.MinY + nativeBounds.MaxY) * 0.5f;
        var regionW = Math.Max(16f, nativeBounds.MaxX - nativeBounds.MinX);
        var regionH = Math.Max(16f, nativeBounds.MaxY - nativeBounds.MinY);
        var zoom = MathF.Min(width / regionW, height / regionH);

        var transform =
            Matrix.CreateTranslation(new Vector3(-centerX, centerY, 0f)) *
            Matrix.CreateScale(new Vector3(zoom, zoom, 1f)) *
            Matrix.CreateTranslation(new Vector3(width * 0.5f, height * 0.5f, 0f));

        using var renderTarget = new RenderTarget2D(gd, width, height, false, SurfaceFormat.Color, DepthFormat.None);
        using var spriteBatch = new SpriteBatch(gd);
        try
        {
            gd.SetRenderTarget(renderTarget);
            gd.Clear(new Color(8, 13, 19));

            spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.NonPremultiplied,
                null,
                null,
                null,
                null,
                transform);
            Submarine.Draw(spriteBatch, editing: true);
            Submarine.DrawFront(spriteBatch, editing: true);
            Submarine.DrawDamageable(spriteBatch, null, editing: true);
            spriteBatch.End();

            gd.SetRenderTarget(null);
            if (useJpeg)
            {
                renderTarget.SaveAsJpeg(outputStream, width, height);
            }
            else
            {
                renderTarget.SaveAsPng(outputStream, width, height);
            }
        }
        finally
        {
            gd.SetRenderTarget(null);
            gd.ScissorRectangle = prevScissor;
        }
    }

    private static bool TryGetOptionalIntInRange(
        JsonElement obj,
        string name,
        int min,
        int max,
        out int? value,
        out string? error)
    {
        value = null;
        error = null;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var parsed))
        {
            error = $"Parameter '{name}' must be an integer.";
            return false;
        }
        if (parsed < min || parsed > max)
        {
            error = $"Parameter '{name}' must be between {min} and {max} (got {parsed}).";
            return false;
        }
        value = parsed;
        return true;
    }

    private string ResolveOutputPath(string? requestedPath, string subName, string ext)
    {
        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            var full = Path.GetFullPath(requestedPath.Trim());
            if (!full.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                !full.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
                !full.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                full += ext;
            }
            return full;
        }

        var baseDir = _modDirProvider();
        var screenshotsDir = !string.IsNullOrWhiteSpace(baseDir)
            ? Path.Combine(baseDir, "screenshots")
            : Path.Combine(Path.GetTempPath(), "BarotraumaMcp", "screenshots");

        var safeName = SanitizeFileName(subName);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        return Path.Combine(screenshotsDir, $"{safeName}_{stamp}{ext}");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim();
        return string.IsNullOrEmpty(cleaned) ? "submarine" : cleaned;
    }

    private sealed record CapturedImage(
        string SubName,
        string CoordinateSpace,
        string Mode,
        string Format,
        string MimeType,
        string OutputPath,
        int Width,
        int Height,
        byte[] ImageBytes,
        BoundsDto? CaptureBounds,
        RectDto SubmarineDimensions);
}
