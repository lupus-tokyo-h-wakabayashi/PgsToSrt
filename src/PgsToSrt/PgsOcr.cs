using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nikse.SubtitleEdit.Core.Common;
using Nikse.SubtitleEdit.Core.SubtitleFormats;
using PgsToSrt.BluRaySup;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors.Transforms;
using TesseractOCR;
using TesseractOCR.Enums;

namespace PgsToSrt;

public class PgsOcr
{
    private const string OcrDiagnosticDirectoryEnvironmentVariable =
        "PGSTOSRT_OCR_DIAGNOSTIC_DIR";

    private readonly Microsoft.Extensions.Logging.ILogger _logger;
    private readonly Subtitle _subtitle = new();

    private readonly string _tesseractVersion;
    private readonly string _libLeptName;
    private readonly string _libLeptVersion;
    private readonly string _ocrDiagnosticDirectory;
    private List<BluRaySupParserImageSharp.PcsData> _bluraySubtitles;

    public string TesseractDataPath { get; set; }
    public string TesseractLanguage { get; set; } = "eng";

    public PgsOcr(Microsoft.Extensions.Logging.ILogger logger, string tesseractVersion, string libLeptName, string libLeptVersion)
    {
        _logger = logger;
        _tesseractVersion = tesseractVersion;
        _libLeptName = libLeptName;
        _libLeptVersion = libLeptVersion;
        _ocrDiagnosticDirectory =
            Environment.GetEnvironmentVariable(
                OcrDiagnosticDirectoryEnvironmentVariable
            )?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(_ocrDiagnosticDirectory))
        {
            Directory.CreateDirectory(_ocrDiagnosticDirectory);

            _logger.LogInformation(
                "PGS OCR input diagnostics enabled. Output directory: {OutputDirectory}",
                _ocrDiagnosticDirectory
            );
        }
    }

    public bool ToSrt(List<BluRaySupParserImageSharp.PcsData> subtitles, string outputFileName)
    {
        _bluraySubtitles = subtitles;

        if (!DoOcrParallel())
            return false;

        try
        {
            Save(outputFileName);
            _logger.LogInformation($"Saved '{outputFileName}' with {_subtitle.Paragraphs.Count} items.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Saving '{outputFileName}' failed:");
            return false;
        }
    }

    private void Save(string outputFileName)
    {
        using var file = new StreamWriter(outputFileName, false, new UTF8Encoding(false));
        file.Write(_subtitle.ToText(new SubRip()));
    }

    private bool DoOcrParallel()
    {
        _logger.LogInformation($"Starting OCR for {_bluraySubtitles.Count} items...");
        _logger.LogInformation($"Tesseract version {_tesseractVersion}");

        var exception = TesseractApi.Initialize(_tesseractVersion, _libLeptName, _libLeptVersion);
        if (exception != null)
        {
            _logger.LogError(exception, $"Failed: {exception.Message}");
            return false;
        }

        var ocrResults = new ConcurrentBag<Paragraph>();

        // Process subtitles in parallel
        Parallel.ForEach(Enumerable.Range(0, _bluraySubtitles.Count), i =>
        {
            try
            {
                using var engine = new Engine(TesseractDataPath, TesseractLanguage);

                var item = _bluraySubtitles[i];

                var paragraph = new Paragraph
                {
                    Number = i + 1,
                    StartTime = new TimeCode(item.StartTime / 90.0),
                    EndTime = new TimeCode(item.EndTime / 90.0),
                    Text = GetText(engine, i)
                };

                ocrResults.Add(paragraph);

                if (i % 50 == 0)
                {
                    _logger.LogInformation($"Processed item {paragraph.Number}.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error processing item {i}: {ex.Message}");
            }
        });

        // Sort the results and add them to the subtitle
        _subtitle.Paragraphs.AddRange(ocrResults.OrderBy(p => p.Number));

        _logger.LogInformation("Finished OCR.");
        return true;
    }

    private string GetText(Engine engine, int index)
    {
        using var bitmap = GetSubtitleBitmap(index);

        SaveOcrSourceDiagnostic(bitmap, index);
        PrepareOcrInput(bitmap);
        SaveOcrInputDiagnostic(bitmap, index);

        using var image = GetPix(bitmap);

        using (var page = engine.Process(
                   image,
                   PageSegMode.Auto))
        {
            var text = NormalizeOcrText(page.Text);

            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        using var fallbackPage = engine.Process(
            image,
            PageSegMode.RawLine);

        return NormalizeOcrText(fallbackPage.Text);
    }

    private static string NormalizeOcrText(
        string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalizedLineEndings = text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');

        return Regex
            .Replace(
                normalizedLineEndings,
                @"\n(?:[ \t]*\n)+",
                "\n")
            .Trim();
    }

    private void SaveOcrSourceDiagnostic(
        Image<Rgba32> bitmap,
        int index)
    {
        if (string.IsNullOrWhiteSpace(_ocrDiagnosticDirectory))
        {
            return;
        }

        var subtitleNumber = index + 1;
        var outputFileName =
            $"ocr-source-{subtitleNumber:D4}.png";
        var outputFilePath =
            Path.Combine(
                _ocrDiagnosticDirectory,
                outputFileName
            );

        bitmap.SaveAsPng(outputFilePath);
    }

    private static void PrepareOcrInput(
        Image<Rgba32> bitmap)
    {
        var originalWidth = bitmap.Width;
        var originalHeight = bitmap.Height;

        bitmap.ProcessPixelRows(
            accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);

                    for (var x = 0; x < row.Length; x++)
                    {
                        var pixel = row[x];

                        row[x] = pixel.A == 0
                            ? Color.White
                            : Color.Black;
                    }
                }
            }
        );

        bitmap.Mutate(
            context =>
                context.Resize(
                    originalWidth * 2,
                    originalHeight * 2,
                    KnownResamplers.NearestNeighbor
                )
        );
    }

    private void SaveOcrInputDiagnostic(
        Image<Rgba32> bitmap,
        int index)
    {
        if (string.IsNullOrWhiteSpace(_ocrDiagnosticDirectory))
        {
            return;
        }

        var subtitleNumber = index + 1;
        var outputFileName =
            $"ocr-input-{subtitleNumber:D4}.png";
        var outputFilePath =
            Path.Combine(
                _ocrDiagnosticDirectory,
                outputFileName
            );

        bitmap.SaveAsPng(outputFilePath);

        var bounds = GetNonTransparentBounds(bitmap);

        if (bounds == null)
        {
            _logger.LogInformation(
                "PGS OCR input {SubtitleNumber}: " +
                "file={FileName}, image={ImageWidth}x{ImageHeight}, " +
                "nonTransparent=none",
                subtitleNumber,
                outputFileName,
                bitmap.Width,
                bitmap.Height
            );

            return;
        }

        var (
            left,
            top,
            right,
            bottom
        ) = bounds.Value;

        var nonTransparentWidth =
            right - left + 1;
        var nonTransparentHeight =
            bottom - top + 1;
        var rightMargin =
            bitmap.Width - right - 1;
        var bottomMargin =
            bitmap.Height - bottom - 1;

        _logger.LogInformation(
            "PGS OCR input {SubtitleNumber}: " +
            "file={FileName}, image={ImageWidth}x{ImageHeight}, " +
            "bounds=({Left},{Top})-({Right},{Bottom}), " +
            "content={ContentWidth}x{ContentHeight}, " +
            "margins=left:{LeftMargin},top:{TopMargin}," +
            "right:{RightMargin},bottom:{BottomMargin}",
            subtitleNumber,
            outputFileName,
            bitmap.Width,
            bitmap.Height,
            left,
            top,
            right,
            bottom,
            nonTransparentWidth,
            nonTransparentHeight,
            left,
            top,
            rightMargin,
            bottomMargin
        );
    }

    private static (
        int Left,
        int Top,
        int Right,
        int Bottom
    )? GetNonTransparentBounds(
        Image<Rgba32> bitmap)
    {
        var left = bitmap.Width;
        var top = bitmap.Height;
        var right = -1;
        var bottom = -1;

        bitmap.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);

                for (var x = 0; x < row.Length; x++)
                {
                    if (row[x].A == 0)
                    {
                        continue;
                    }

                    if (x < left)
                    {
                        left = x;
                    }

                    if (x > right)
                    {
                        right = x;
                    }

                    if (y < top)
                    {
                        top = y;
                    }

                    if (y > bottom)
                    {
                        bottom = y;
                    }
                }
            }
        });

        if (right < 0 || bottom < 0)
        {
            return null;
        }

        return (
            left,
            top,
            right,
            bottom
        );
    }

    private static TesseractOCR.Pix.Image GetPix(Image<Rgba32> bitmap)
    {
        byte[] bytes;
        using (var stream = new MemoryStream())
        {
            bitmap.SaveAsBmp(stream);
            bytes = stream.ToArray();
        }
        return TesseractOCR.Pix.Image.LoadFromMemory(bytes);
    }

    private Image<Rgba32> GetSubtitleBitmap(int index)
    {
        return _bluraySubtitles[index].GetRgba32();
    }
}
