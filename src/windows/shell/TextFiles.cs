using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// R15 Mo Text: reading, encoding detection, line endings, highlighting
// tokens and protected publication for plain-text formats. No UI here, so
// the rules stay testable and the view stays small.
internal sealed class TextContent
{
    internal string Text;            // newlines normalized to \n
    internal string EncodingKey;     // a key of TextFiles.Encodings
    internal string Newline;         // "\r\n", "\n" or "\r"
    internal bool MixedNewlines;
    internal string Digest;          // SHA-256 of the bytes read, for protected updates
}

internal struct TextToken
{
    internal int Start, Length;
    internal TextFiles.Kind Kind;
    internal TextToken(int start, int length, TextFiles.Kind kind) { Start = start; Length = length; Kind = kind; }
}

internal static class TextFiles
{
    internal const long MaxBytes = 32L << 20;
    internal const int HighlightLimit = 1 << 20;   // characters; larger files open without colors
    internal static readonly string[] Extensions = { ".txt", ".log", ".md", ".markdown", ".json", ".xml", ".html", ".htm" };

    internal enum Kind { Plain, Key, String, Number, Keyword, Comment, Tag, Attribute, Heading, Code, Link, Emphasis }

    // Key → (label, encoding factory, byte order mark).
    internal static readonly string[] EncodingKeys = { "utf-8", "utf-8-bom", "utf-16le", "utf-16be", "windows-1256", "windows-1252" };

    internal static string EncodingLabel(string key) {
        switch (key) {
            case "utf-8": return "UTF-8";
            case "utf-8-bom": return "UTF-8 BOM";
            case "utf-16le": return "UTF-16 LE";
            case "utf-16be": return "UTF-16 BE";
            case "windows-1256": return "Windows-1256";
            default: return "Windows-1252";
        }
    }

    // Encoders refuse characters the encoding cannot hold instead of
    // silently writing "?" into the user's file.
    internal static Encoding Strict(string key) {
        switch (key) {
            case "utf-8": case "utf-8-bom": return new UTF8Encoding(false, true);
            case "utf-16le": return new UnicodeEncoding(false, false, true);
            case "utf-16be": return new UnicodeEncoding(true, false, true);
            default:
                return Encoding.GetEncoding(key == "windows-1256" ? 1256 : 1252,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
    }

    static byte[] Preamble(string key) {
        switch (key) {
            case "utf-8-bom": return new byte[] { 0xEF, 0xBB, 0xBF };
            case "utf-16le": return new byte[] { 0xFF, 0xFE };
            case "utf-16be": return new byte[] { 0xFE, 0xFF };
            default: return new byte[0];
        }
    }

    internal static bool IsText(string extension) { return Extensions.Contains(extension); }

    internal static string Format(string extension) {
        switch (extension) {
            case ".json": return "JSON";
            case ".xml": return "XML";
            case ".html": case ".htm": return "HTML";
            case ".md": case ".markdown": return "Markdown";
            case ".log": return "Log";
            default: return "Text";
        }
    }

    internal static string Digest(byte[] bytes) {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
    }

    internal static byte[] ReadLocal(string path) {
        string full = Path.GetFullPath(path);
        if (full.Substring(2).Contains(":")) throw new IOException("UnsupportedTextPath");
        using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            if (input.Length > MaxBytes) throw new IOException("TextTooLarge");
            var bytes = new byte[input.Length];
            int read = 0;
            while (read < bytes.Length) {
                int got = input.Read(bytes, read, bytes.Length - read);
                if (got == 0) break;
                read += got;
            }
            if (read != bytes.Length) Array.Resize(ref bytes, read);
            return bytes;
        }
    }

    // Byte order marks decide; otherwise strict UTF-8, then UTF-16 without a
    // mark (alternate zero bytes), then the Arabic or Western Windows code page.
    internal static string Detect(byte[] bytes) {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return "utf-8-bom";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return "utf-16le";
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return "utf-16be";
        int sample = Math.Min(bytes.Length, 4096), evenZero = 0, oddZero = 0;
        for (int i = 0; i + 1 < sample; i += 2) {
            if (bytes[i] == 0) evenZero++;
            if (bytes[i + 1] == 0) oddZero++;
        }
        if (sample >= 4 && oddZero > sample / 8 && evenZero == 0) return "utf-16le";
        if (sample >= 4 && evenZero > sample / 8 && oddZero == 0) return "utf-16be";
        try { new UTF8Encoding(false, true).GetString(bytes); return "utf-8"; }
        catch (DecoderFallbackException) { }
        // Windows-1256 puts Arabic letters at 0xC1–0xFE; Western text uses
        // that range for scattered accented letters only.
        int high = 0, arabic = 0;
        foreach (byte b in bytes) {
            if (b < 0x80) continue;
            high++;
            if ((b >= 0xC1 && b <= 0xDA) || (b >= 0xDD && b <= 0xE6) || b == 0xE1 || (b >= 0xE3 && b <= 0xE6) || b == 0xEC || b == 0xED)
                arabic++;
        }
        return high > 0 && arabic * 2 >= high ? "windows-1256" : "windows-1252";
    }

    internal static TextContent Decode(byte[] bytes, string key) {
        string text;
        int skip = 0;
        if (key == "utf-8-bom" && bytes.Length >= 3 && bytes[0] == 0xEF) skip = 3;
        if ((key == "utf-16le" || key == "utf-16be") && bytes.Length >= 2 &&
            ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) skip = 2;
        try { text = Strict(key).GetString(bytes, skip, bytes.Length - skip); }
        catch (DecoderFallbackException) { throw new IOException("TextEncodingMismatch"); }
        catch (ArgumentException) { throw new IOException("TextEncodingMismatch"); }
        if (text.IndexOf('\0') >= 0) throw new IOException("BinaryText");
        int crlf = 0, lf = 0, cr = 0;
        for (int i = 0; i < text.Length; i++) {
            if (text[i] == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') { crlf++; i++; } else cr++; }
            else if (text[i] == '\n') lf++;
        }
        string newline = crlf >= lf && crlf >= cr ? "\r\n" : lf >= cr ? "\n" : "\r";
        if (crlf + lf + cr == 0) newline = "\r\n";
        return new TextContent {
            Text = text.Replace("\r\n", "\n").Replace('\r', '\n'), EncodingKey = key, Newline = newline,
            MixedNewlines = (crlf > 0 ? 1 : 0) + (lf > 0 ? 1 : 0) + (cr > 0 ? 1 : 0) > 1, Digest = Digest(bytes)
        };
    }

    internal static TextContent Load(string path, string key = null) {
        var bytes = ReadLocal(path);
        return Decode(bytes, key ?? Detect(bytes));
    }

    // Throws EncoderFallbackException when the text holds characters the
    // chosen encoding cannot store.
    internal static byte[] Encode(string text, string key, string newline) {
        string body = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (newline != "\n") body = body.Replace("\n", newline);
        var data = Strict(key).GetBytes(body);
        var mark = Preamble(key);
        if (mark.Length == 0) return data;
        var all = new byte[mark.Length + data.Length];
        Buffer.BlockCopy(mark, 0, all, 0, mark.Length);
        Buffer.BlockCopy(data, 0, all, mark.Length, data.Length);
        return all;
    }

    // The first strong character decides the paragraph direction, as Windows
    // Notepad does.
    internal static bool StartsRightToLeft(string text) {
        foreach (char c in text) {
            if ((c >= '\u0590' && c <= '\u08FF') || (c >= '\uFB1D' && c <= '\uFDFF') || (c >= '\uFE70' && c <= '\uFEFF')) return true;
            if (char.IsLetter(c)) return false;
        }
        return false;
    }

    // Create-only publication: the file appears complete or not at all and
    // never replaces an existing file.
    internal static string PublishNew(string path, byte[] bytes) {
        string full = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(full), "." + Guid.NewGuid().ToString("N") + ".modocs-text");
        try {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (File.Exists(full) || Directory.Exists(full)) throw new IOException("UnsafeDestination");
            try { File.Move(temp, full); }
            catch (IOException) { if (File.Exists(full)) throw new IOException("UnsafeDestination"); throw; }
        } finally { File.Delete(temp); }
        return Digest(bytes);
    }

    // Replace a copy this tab published, keeping the exact previous bytes in
    // name.previous-<id>.ext. Refuses when the file changed since MoDocs last
    // wrote it; if it changes during the replacement, the other version is the
    // one retained beside it.
    internal static string Update(string path, byte[] bytes, string expected) {
        string full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("UnsafeDestination");
        if (Digest(ReadLocal(full)) != expected) throw new IOException("DestinationChanged");
        string folder = Path.GetDirectoryName(full), ext = Path.GetExtension(full);
        string temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".modocs-text");
        string backup = Path.Combine(folder, Path.GetFileNameWithoutExtension(full) + ".previous-" + Guid.NewGuid().ToString("N") + ext);
        try {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            File.Replace(temp, full, backup, true);
        } finally { File.Delete(temp); }
        if (Digest(File.ReadAllBytes(backup)) != expected) throw new IOException("ChangedRetained");
        return Digest(bytes);
    }

    // ---- Highlighting --------------------------------------------------

    static readonly Regex JsonTokens = new Regex(
        "(?<string>\"(?:[^\"\\\\\\n]|\\\\.)*\")(?<key>\\s*:)?|(?<number>-?\\b\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?\\b)|(?<keyword>\\b(?:true|false|null)\\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex MarkupTokens = new Regex(
        "(?<comment><!--[\\s\\S]*?(?:-->|$))|(?<code><!\\[CDATA\\[[\\s\\S]*?(?:\\]\\]>|$))|(?<keyword><[!?][^>]*>)" +
        "|(?<tag></?[A-Za-z_][\\w:.-]*)(?<attrs>(?:\\s+[^\\s=>/]+(?:\\s*=\\s*(?:\"[^\"]*\"|'[^']*'|[^\\s>]+))?)*)\\s*/?>" +
        "|(?<link>&(?:#\\d+|#x[0-9A-Fa-f]+|\\w+);)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex Attribute = new Regex("(?<name>[^\\s=>/]+)(?:\\s*=\\s*(?<value>\"[^\"]*\"|'[^']*'|[^\\s>]+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex MarkdownTokens = new Regex(
        "(?<code>^```[^\\n]*\\n[\\s\\S]*?(?:^```[^\\n]*$|\\z)|`[^`\\n]+`)|(?<heading>^#{1,6}[ \\t].*$)" +
        "|(?<keyword>^[ \\t]*(?:[-*+]|\\d+[.)])[ \\t]|^>[ \\t]?)|(?<link>!?\\[[^\\]\\n]*\\]\\([^)\\n]*\\)|<https?://[^>\\s]+>)" +
        "|(?<emphasis>\\*\\*[^*\\n]+\\*\\*|__[^_\\n]+__|\\*[^*\\s][^*\\n]*\\*|_[^_\\s][^_\\n]*_)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    static readonly Regex LogTokens = new Regex(
        "(?<comment>^\\d{4}-\\d{2}-\\d{2}[T ][\\d:.,]+Z?)|(?<string>\\b(?:ERROR|FATAL|CRITICAL|FAIL(?:ED)?)\\b)|(?<keyword>\\b(?:WARN(?:ING)?)\\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    internal static List<TextToken> Tokens(string text, string format) {
        var found = new List<TextToken>();
        if (text.Length > HighlightLimit) return found;
        Regex pattern = format == "JSON" ? JsonTokens : format == "XML" || format == "HTML" ? MarkupTokens :
            format == "Markdown" ? MarkdownTokens : format == "Log" ? LogTokens : null;
        if (pattern == null) return found;
        foreach (Match m in pattern.Matches(text)) {
            if (format == "JSON") {
                if (m.Groups["string"].Success)
                    found.Add(new TextToken(m.Groups["string"].Index, m.Groups["string"].Length, m.Groups["key"].Success ? Kind.Key : Kind.String));
                else if (m.Groups["number"].Success) found.Add(new TextToken(m.Index, m.Length, Kind.Number));
                else found.Add(new TextToken(m.Index, m.Length, Kind.Keyword));
            } else if (pattern == MarkupTokens) {
                if (m.Groups["comment"].Success) found.Add(new TextToken(m.Index, m.Length, Kind.Comment));
                else if (m.Groups["code"].Success) found.Add(new TextToken(m.Index, m.Length, Kind.Code));
                else if (m.Groups["keyword"].Success) found.Add(new TextToken(m.Index, m.Length, Kind.Keyword));
                else if (m.Groups["link"].Success) found.Add(new TextToken(m.Index, m.Length, Kind.Link));
                else {
                    found.Add(new TextToken(m.Groups["tag"].Index, m.Groups["tag"].Length, Kind.Tag));
                    var attrs = m.Groups["attrs"];
                    foreach (Match a in Attribute.Matches(attrs.Value)) {
                        found.Add(new TextToken(attrs.Index + a.Groups["name"].Index, a.Groups["name"].Length, Kind.Attribute));
                        if (a.Groups["value"].Success)
                            found.Add(new TextToken(attrs.Index + a.Groups["value"].Index, a.Groups["value"].Length, Kind.String));
                    }
                    int end = attrs.Index + attrs.Length;
                    found.Add(new TextToken(end, m.Index + m.Length - end, Kind.Tag));
                }
            } else {
                foreach (var name in new[] { "code", "heading", "keyword", "link", "emphasis", "comment", "string" }) {
                    var g = m.Groups[name];
                    if (!g.Success) continue;
                    Kind kind = name == "code" ? Kind.Code : name == "heading" ? Kind.Heading : name == "keyword" ? Kind.Keyword :
                        name == "link" ? Kind.Link : name == "emphasis" ? Kind.Emphasis : name == "comment" ? Kind.Comment : Kind.String;
                    found.Add(new TextToken(g.Index, g.Length, kind));
                    break;
                }
            }
        }
        found.RemoveAll(t => t.Length <= 0);
        return found;
    }

    // ---- Structure checks and formatting -------------------------------

    // Null when the JSON is well formed, otherwise "line:column message".
    internal static string CheckJson(string text, out object value) {
        value = null;
        try {
            var reader = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
            value = reader.DeserializeObject(text);
            if (value == null && text.Trim() != "null") return "1:1";
            return null;
        } catch (ArgumentException ex) { return ex.Message; }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    internal static string FormatJson(string text) {
        // Re-indents without reinterpreting numbers or strings: the tokens
        // are copied exactly, only whitespace between them changes.
        var output = new StringBuilder(text.Length + text.Length / 4);
        int depth = 0;
        bool inString = false, escaped = false;
        foreach (char c in text) {
            if (inString) {
                output.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c) {
                case '"': inString = true; output.Append(c); break;
                case '{': case '[':
                    output.Append(c); depth++; output.Append('\n').Append(' ', depth * 2); break;
                case '}': case ']':
                    depth = Math.Max(0, depth - 1);
                    TrimEmptyLine(output, c == '}' ? '{' : '[');
                    if (output[output.Length - 1] != '{' && output[output.Length - 1] != '[')
                        output.Append('\n').Append(' ', depth * 2);
                    output.Append(c); break;
                case ',': output.Append(c).Append('\n').Append(' ', depth * 2); break;
                case ':': output.Append(": "); break;
                case ' ': case '\t': case '\n': case '\r': break;
                default: output.Append(c); break;
            }
        }
        return output.ToString();
    }

    static void TrimEmptyLine(StringBuilder output, char opener) {
        int i = output.Length;
        while (i > 0 && (output[i - 1] == ' ' || output[i - 1] == '\n')) i--;
        if (i > 0 && output[i - 1] == opener) output.Length = i;
    }

    static System.Xml.XmlReaderSettings XmlSafety() {
        return new System.Xml.XmlReaderSettings {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = HighlightLimit * 32L
        };
    }

    // DTDs and external entities are refused: a file can never make MoDocs
    // fetch or expand anything.
    internal static string CheckXml(string text) {
        try {
            using (var reader = System.Xml.XmlReader.Create(new StringReader(text), XmlSafety()))
                while (reader.Read()) { }
            return null;
        } catch (System.Xml.XmlException ex) { return ex.LineNumber + ":" + ex.LinePosition + " " + ex.Message; }
    }

    internal static string FormatXml(string text) {
        var document = new System.Xml.XmlDocument { PreserveWhitespace = false, XmlResolver = null };
        using (var reader = System.Xml.XmlReader.Create(new StringReader(text), XmlSafety())) document.Load(reader);
        var output = new StringBuilder();
        var settings = new System.Xml.XmlWriterSettings { Indent = true, IndentChars = "  ", NewLineChars = "\n",
            OmitXmlDeclaration = document.FirstChild == null || document.FirstChild.NodeType != System.Xml.XmlNodeType.XmlDeclaration };
        using (var writer = System.Xml.XmlWriter.Create(output, settings)) document.Save(writer);
        string result = output.ToString();
        // XmlWriter over a StringBuilder declares UTF-16; keep the declaration the file had.
        if (!settings.OmitXmlDeclaration)
            result = Regex.Replace(result, "^<\\?xml[^>]*\\?>", document.FirstChild.OuterXml);
        return result;
    }
}
