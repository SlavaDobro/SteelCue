using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace SteelCue.App.Services;

public sealed class DocumentImportException(string message) : Exception(message);

/// <summary>Извлекает текст из PDF, DOCX, TXT и MD для справочного текста. Файлы никуда не отправляются.</summary>
public static partial class DocumentImporter
{
    public const long MaxFileBytes = 20 * 1024 * 1024;

    public const string DialogFilter = "Документы (*.pdf;*.docx;*.txt;*.md)|*.pdf;*.docx;*.txt;*.md|Все файлы (*.*)|*.*";

    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static int _codePagesRegistered;

    public static string ReadText(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new DocumentImportException("файл не найден");
        }

        if (info.Length > MaxFileBytes)
        {
            throw new DocumentImportException("файл больше 20 МБ");
        }

        var text = info.Extension.ToLowerInvariant() switch
        {
            ".pdf" => ReadPdf(path),
            ".docx" => ReadDocx(path),
            ".txt" or ".md" => ReadPlain(path),
            ".doc" => throw new DocumentImportException("старый формат .doc не поддерживается, сохраните файл как .docx"),
            _ => throw new DocumentImportException("поддерживаются PDF, DOCX, TXT и MD"),
        };

        text = ExtraBlankLines().Replace(text.Replace("\r\n", "\n").Trim(), "\n\n");
        if (text.Length == 0)
        {
            throw new DocumentImportException(info.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                ? "в PDF нет текста (похоже на скан)"
                : "в файле нет текста");
        }

        return text;
    }

    private static string ReadPlain(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            // UTF-8 (с BOM или без) читаем строго, чтобы отличить его от Windows-1251.
            var offset = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }

            return Encoding.GetEncoding(1251).GetString(bytes);
        }
    }

    private static string ReadDocx(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.GetEntry("word/document.xml")
                        ?? throw new DocumentImportException("файл не похож на документ Word");
            using var stream = entry.Open();
            var document = XDocument.Load(stream);

            var builder = new StringBuilder();
            foreach (var paragraph in document.Descendants(Word + "p"))
            {
                foreach (var node in paragraph.Descendants())
                {
                    if (node.Name == Word + "t")
                    {
                        builder.Append(node.Value);
                    }
                    else if (node.Name == Word + "tab")
                    {
                        builder.Append('\t');
                    }
                    else if (node.Name == Word + "br" || node.Name == Word + "cr")
                    {
                        builder.Append('\n');
                    }
                }

                builder.Append('\n');
            }

            return builder.ToString();
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
        {
            throw new DocumentImportException("файл повреждён или это не DOCX");
        }
    }

    private static string ReadPdf(string path)
    {
        try
        {
            using var document = PdfDocument.Open(path);
            var builder = new StringBuilder();
            foreach (var page in document.GetPages())
            {
                builder.AppendLine(ContentOrderTextExtractor.GetText(page));
            }

            return builder.ToString();
        }
        catch (Exception ex) when (ex.GetType().Name.Contains("Encrypted", StringComparison.Ordinal))
        {
            throw new DocumentImportException("PDF защищён паролем");
        }
        catch (Exception ex) when (ex is not DocumentImportException and not IOException and not UnauthorizedAccessException)
        {
            throw new DocumentImportException("не удалось прочитать PDF");
        }
    }

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBlankLines();
}
