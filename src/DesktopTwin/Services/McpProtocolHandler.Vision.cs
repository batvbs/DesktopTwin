using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static bool TryDecodeScreenshot(string? data, out Bitmap? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(data))
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(data);
            using var stream = new MemoryStream(bytes);
            using var decoded = new Bitmap(stream);
            // Bitmap(Stream) 依赖输入流生命周期；复制为独立位图再释放流。
            bitmap = new Bitmap(decoded);
            return true;
        }
        catch (Exception)
        {
            bitmap = null;
            return false;
        }
    }

    private static string EncodePngBase64(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static double FrameScreenToImageX(FrameState frame, double screenX) =>
        frame.ScaleX > 0 ? (screenX - frame.ImageLeft) / frame.ScaleX : screenX - frame.ImageLeft;

    private static double FrameScreenToImageY(FrameState frame, double screenY) =>
        frame.ScaleY > 0 ? (screenY - frame.ImageTop) / frame.ScaleY : screenY - frame.ImageTop;

    /// <summary>
    /// 按 UIA 节点的屏幕边界在截图上画编号框。主图不变，只额外返回一张只读标注图。
    /// </summary>
    private static bool TryBuildAnnotatedImage(
        FrameState? frame,
        string? screenshotData,
        JsonObject? uia,
        out string? annotatedData,
        out JsonObject? metadata,
        out string? warning)
    {
        annotatedData = null;
        metadata = null;
        warning = null;
        if (frame is null)
        {
            warning = "annotated_image_unavailable: 缺少可用的截图帧，无法生成标注图。";
            return false;
        }

        if (uia?["nodes"] is not JsonArray nodes || nodes.Count == 0)
        {
            warning = "annotated_image_unavailable: UIA 树为空，无法生成标注图。";
            return false;
        }

        if (!TryDecodeScreenshot(screenshotData, out var bitmap) || bitmap is null)
        {
            warning = "annotated_image_unavailable: 截图数据无法解码。";
            return false;
        }

        using (bitmap)
        {
            var labels = new JsonArray();
            using var graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var fontSize = Math.Clamp(Math.Min(bitmap.Width, bitmap.Height) / 36f, 10f, 20f);
            using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var boxPen = new Pen(Color.FromArgb(255, 230, 57, 70), Math.Max(1f, fontSize / 9f));
            using var labelBrush = new SolidBrush(Color.FromArgb(230, 230, 57, 70));
            using var textBrush = new SolidBrush(Color.White);
            var label = 0;
            foreach (var node in nodes)
            {
                if (label >= 64 || node is not JsonObject element)
                {
                    break;
                }

                if (ReadBoolean(element["isOffscreen"]) || ReadBoolean(element["isPassword"]))
                {
                    continue;
                }

                if (element["bounds"] is not JsonObject bounds)
                {
                    continue;
                }

                var left = ReadDouble(bounds["left"]) ?? 0;
                var top = ReadDouble(bounds["top"]) ?? 0;
                var width = ReadDouble(bounds["width"]) ?? 0;
                var height = ReadDouble(bounds["height"]) ?? 0;
                if (width <= 0 || height <= 0)
                {
                    continue;
                }

                var imageLeft = FrameScreenToImageX(frame, left);
                var imageTop = FrameScreenToImageY(frame, top);
                var imageRight = FrameScreenToImageX(frame, left + width);
                var imageBottom = FrameScreenToImageY(frame, top + height);
                var clipLeft = Math.Clamp(imageLeft, 0, bitmap.Width);
                var clipTop = Math.Clamp(imageTop, 0, bitmap.Height);
                var clipRight = Math.Clamp(imageRight, 0, bitmap.Width);
                var clipBottom = Math.Clamp(imageBottom, 0, bitmap.Height);
                if (clipRight - clipLeft < 2 || clipBottom - clipTop < 2)
                {
                    continue;
                }

                label++;
                var rect = new RectangleF(
                    (float)clipLeft,
                    (float)clipTop,
                    (float)(clipRight - clipLeft),
                    (float)(clipBottom - clipTop));
                graphics.DrawRectangle(boxPen, rect.X, rect.Y, rect.Width, rect.Height);

                var tag = label.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var measured = graphics.MeasureString(tag, font);
                var tagRect = new RectangleF(
                    rect.X,
                    Math.Max(0, rect.Y - measured.Height - 2),
                    measured.Width + 6,
                    measured.Height + 2);
                if (tagRect.Y + tagRect.Height > rect.Y)
                {
                    tagRect.Y = rect.Y;
                }

                graphics.FillRectangle(labelBrush, tagRect);
                graphics.DrawString(tag, font, textBrush, tagRect.X + 3, tagRect.Y + 1);

                labels.Add(new JsonObject
                {
                    ["label"] = label,
                    ["elementId"] = element["elementId"]?.DeepClone(),
                    ["name"] = element["name"]?.DeepClone(),
                    ["controlType"] = element["controlType"]?.DeepClone(),
                    ["bounds"] = new JsonObject
                    {
                        ["left"] = Math.Round(clipLeft),
                        ["top"] = Math.Round(clipTop),
                        ["width"] = Math.Round(clipRight - clipLeft),
                        ["height"] = Math.Round(clipBottom - clipTop)
                    }
                });
            }

            if (labels.Count == 0)
            {
                warning = "annotated_image_unavailable: 当前截图范围内没有可标注的 UIA 节点。";
                return false;
            }

            annotatedData = EncodePngBase64(bitmap);
            metadata = new JsonObject
            {
                ["mimeType"] = "image/png",
                ["width"] = bitmap.Width,
                ["height"] = bitmap.Height,
                ["sourceFrameId"] = frame.Id,
                ["labels"] = labels
            };
            return true;
        }
    }

    /// <summary>
    /// 生成左旧右新的对比拼图；主图保持不变。
    /// </summary>
    private static bool TryBuildKeyframeComparison(
        string? previousData,
        string? currentData,
        string previousFrameId,
        out string? comparisonData,
        out JsonObject? metadata,
        out string? warning)
    {
        comparisonData = null;
        metadata = null;
        warning = null;
        if (!TryDecodeScreenshot(previousData, out var previous) || previous is null)
        {
            warning = "keyframes_unavailable: 上一帧截图无法解码。";
            return false;
        }

        if (!TryDecodeScreenshot(currentData, out var current) || current is null)
        {
            previous.Dispose();
            warning = "keyframes_unavailable: 当前帧截图无法解码。";
            return false;
        }

        using (previous)
        using (current)
        {
            const int gap = 8;
            var width = previous.Width + gap + current.Width;
            var height = Math.Max(previous.Height, current.Height);
            if (width <= 0 || height <= 0)
            {
                warning = "keyframes_unavailable: 截图尺寸无效。";
                return false;
            }

            using var canvas = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(canvas))
            {
                graphics.Clear(Color.Black);
                graphics.DrawImageUnscaled(previous, 0, 0);
                graphics.DrawImageUnscaled(current, previous.Width + gap, 0);
            }

            comparisonData = EncodePngBase64(canvas);
            metadata = new JsonObject
            {
                ["mimeType"] = "image/png",
                ["width"] = width,
                ["height"] = height,
                ["gap"] = gap,
                ["previousFrameId"] = previousFrameId,
                ["previous"] = new JsonObject
                {
                    ["width"] = previous.Width,
                    ["height"] = previous.Height
                },
                ["current"] = new JsonObject
                {
                    ["width"] = current.Width,
                    ["height"] = current.Height
                }
            };
            return true;
        }
    }
}
