using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static readonly HashSet<string> CoordinateSpaces = new(StringComparer.Ordinal)
    {
        "screen",
        "image_pixels",
        "image_fraction",
        "normalized_1000"
    };

    private static string? ValidateViewDimensions(
        string coordinateSpace,
        long? viewWidth,
        long? viewHeight)
    {
        if (!string.Equals(coordinateSpace, "image_pixels", StringComparison.Ordinal))
        {
            return viewWidth.HasValue || viewHeight.HasValue
                ? "viewWidth/viewHeight 只能和 coordinateSpace=image_pixels 一起使用。"
                : null;
        }

        if (viewWidth.HasValue != viewHeight.HasValue)
        {
            return "viewWidth 和 viewHeight 必须同时提供。";
        }

        if (viewWidth is < 1 or > 16384 || viewHeight is < 1 or > 16384)
        {
            return "viewWidth/viewHeight 必须在 1–16384 之间。";
        }

        return null;
    }

    private readonly record struct CoordinateConversionResult(string? ErrorCode, string? ErrorMessage);

    private static CoordinateConversionResult ConvertActStepCoordinates(
        JsonObject step,
        string action,
        FrameState frame,
        string coordinateSpace,
        long? viewWidth,
        long? viewHeight)
    {
        var pairs = action switch
        {
            "click" or "move" or "scroll" => new[] { ("x", "y") },
            "drag" => new[] { ("fromX", "fromY"), ("toX", "toY") },
            _ => Array.Empty<(string, string)>()
        };

        foreach (var (xKey, yKey) in pairs)
        {
            if (step[xKey] is null && step[yKey] is null)
            {
                continue;
            }

            if (ReadDouble(step[xKey]) is not { } x || ReadDouble(step[yKey]) is not { } y)
            {
                return new CoordinateConversionResult(
                    "invalid_arguments",
                    $"{action} 的 {xKey}/{yKey} 必须是数字。");
            }

            var convertedX = ConvertCoordinate(
                frame,
                coordinateSpace,
                x,
                isX: true,
                viewWidth,
                viewHeight,
                out var xError);
            if (xError is not null)
            {
                return new CoordinateConversionResult("invalid_coordinates", xError);
            }

            var convertedY = ConvertCoordinate(
                frame,
                coordinateSpace,
                y,
                isX: false,
                viewWidth,
                viewHeight,
                out var yError);
            if (yError is not null)
            {
                return new CoordinateConversionResult("invalid_coordinates", yError);
            }

            step[xKey] = JsonValue.Create(convertedX);
            step[yKey] = JsonValue.Create(convertedY);
        }

        return new CoordinateConversionResult(null, null);
    }

    private static long ConvertCoordinate(
        FrameState frame,
        string coordinateSpace,
        double value,
        bool isX,
        long? viewWidth,
        long? viewHeight,
        out string? error)
    {
        error = null;
        var imageSize = isX ? frame.ImageWidth : frame.ImageHeight;
        if (imageSize <= 0)
        {
            error = "截图帧缺少有效的图像尺寸。";
            return 0;
        }

        double fraction;
        switch (coordinateSpace)
        {
            case "image_pixels":
            {
                var denominator = isX
                    ? viewWidth ?? frame.ImageWidth
                    : viewHeight ?? frame.ImageHeight;
                if (value < 0 || value >= denominator)
                {
                    error = $"坐标 {value} 超出图像像素范围 [0,{denominator})。";
                    return 0;
                }

                fraction = value / denominator;
                break;
            }
            case "image_fraction":
                if (double.IsNaN(value) || value < 0 || value >= 1)
                {
                    error = $"image_fraction 坐标 {value} 必须在 [0,1) 内。";
                    return 0;
                }

                fraction = value;
                break;
            case "normalized_1000":
                if (double.IsNaN(value) || value < 0 || value > 1000)
                {
                    error = $"normalized_1000 坐标 {value} 必须在 0–1000 之间。";
                    return 0;
                }

                fraction = value / 1000.0;
                break;
            default:
                error = "未知坐标空间。";
                return 0;
        }

        var imageLeft = isX ? frame.ImageLeft : frame.ImageTop;
        var scale = isX ? frame.ScaleX : frame.ScaleY;
        var captureLeft = isX ? frame.CaptureLeft : frame.CaptureTop;
        var captureSize = isX ? frame.CaptureWidth : frame.CaptureHeight;
        var screen = imageLeft + (fraction * imageSize * scale);
        var rounded = (long)Math.Round(screen, MidpointRounding.AwayFromZero);
        if (captureSize > 0)
        {
            var minimum = captureLeft;
            var maximum = captureLeft + captureSize - 1L;
            if (rounded < minimum)
            {
                rounded = minimum;
            }
            else if (rounded > maximum)
            {
                rounded = maximum;
            }
        }

        return rounded;
    }
}
