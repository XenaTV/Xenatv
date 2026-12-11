using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Xml;
using Microsoft.Win32;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace XenaTV.Windows
{
    public sealed class Source
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Address { get; set; }
        public string UserName { get; set; }
        public string Secret { get; set; }
        public string UserAgent { get; set; }
        public string Referer { get; set; }
        public string EpgAddress { get; set; }
    }

    public sealed class CatalogItem
    {
        public string Id { get; set; }
        public string SourceId { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public string Category { get; set; }
        public string Url { get; set; }
        public string TvgId { get; set; }
        public string Logo { get; set; }
        public string UserAgent { get; set; }
        public string Referer { get; set; }
        public string ProviderId { get; set; }
        public string ParentId { get; set; }
        public int Season { get; set; }
        public int Episode { get; set; }
    }

    internal sealed class PlaybackProgressEntry
    {
        public string ItemKey { get; set; }
        public long PositionMs { get; set; }
        public long DurationMs { get; set; }
        public long UpdatedUtcTicks { get; set; }
    }

    internal static class PlaybackProgressStore
    {
        private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenaTV", "Windows");
        private static readonly string PathName = Path.Combine(Root, "playback-progress.dpapi");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 20 };
        private static readonly object Gate = new object();

        public static Dictionary<string, PlaybackProgressEntry> Load()
        {
            lock (Gate)
            {
                try
                {
                    if (!File.Exists(PathName)) return new Dictionary<string, PlaybackProgressEntry>(StringComparer.Ordinal);
                    byte[] protectedBytes = File.ReadAllBytes(PathName);
                    byte[] clear = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                    List<PlaybackProgressEntry> entries = Json.Deserialize<List<PlaybackProgressEntry>>(Encoding.UTF8.GetString(clear));
                    return (entries ?? new List<PlaybackProgressEntry>())
                        .Where(entry => entry != null && !String.IsNullOrWhiteSpace(entry.ItemKey) && entry.PositionMs >= 0 && entry.DurationMs > 0)
                        .OrderByDescending(entry => entry.UpdatedUtcTicks)
                        .Take(1000)
                        .GroupBy(entry => entry.ItemKey, StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                }
                catch { return new Dictionary<string, PlaybackProgressEntry>(StringComparer.Ordinal); }
            }
        }

        public static void Save(IEnumerable<PlaybackProgressEntry> entries)
        {
            if (entries == null) return;
            lock (Gate)
            {
                Directory.CreateDirectory(Root);
                string temporary = PathName + ".new";
                try
                {
                    List<PlaybackProgressEntry> snapshot = entries
                        .Where(entry => entry != null && !String.IsNullOrWhiteSpace(entry.ItemKey) && entry.PositionMs >= 0 && entry.DurationMs > 0)
                        .OrderByDescending(entry => entry.UpdatedUtcTicks).Take(1000).ToList();
                    byte[] clear = Encoding.UTF8.GetBytes(Json.Serialize(snapshot));
                    byte[] protectedBytes = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                    File.WriteAllBytes(temporary, protectedBytes);
                    if (File.Exists(PathName)) File.Replace(temporary, PathName, null);
                    else File.Move(temporary, PathName);
                }
                catch
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                    throw;
                }
            }
        }
    }

    public sealed class AppState
    {
        public List<Source> Sources { get; set; }
        public List<CatalogItem> Items { get; set; }
        public List<string> FavoriteItemKeys { get; set; }
        public List<string> RecentItemKeys { get; set; }
        public AppState()
        {
            Sources = new List<Source>();
            Items = new List<CatalogItem>();
            FavoriteItemKeys = new List<string>();
            RecentItemKeys = new List<string>();
        }

        public void Normalize()
        {
            if (Sources == null) Sources = new List<Source>();
            else Sources = Sources.Where(source => source != null).ToList();
            if (Items == null) Items = new List<CatalogItem>();
            else Items = Items.Where(item => item != null).ToList();
            if (FavoriteItemKeys == null) FavoriteItemKeys = new List<string>();
            else FavoriteItemKeys = FavoriteItemKeys.Where(key => !String.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).ToList();
            if (RecentItemKeys == null) RecentItemKeys = new List<string>();
            else RecentItemKeys = RecentItemKeys.Where(key => !String.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).Take(40).ToList();
        }
    }

    internal static class AppStore
    {
        private static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenaTV", "Windows");
        private static readonly string StatePath = Path.Combine(Root, "state.dpapi");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 100 };
        private static readonly object Gate = new object();
        private static readonly byte[] ChunkedMagic = Encoding.ASCII.GetBytes("XENATV02");
        private const int ChunkSize = 5000;
        private const int MaxStoredItems = 1000000;
        private const int MaxProtectedBlockBytes = 128 * 1024 * 1024;

        public static AppState Load()
        {
            if (!File.Exists(StatePath)) return new AppState();
            lock (Gate)
            {
                try { return LoadFromPath(StatePath); }
                catch
                {
                    throw new InvalidDataException("O armazenamento local não pôde ser aberto pela conta atual. O arquivo foi preservado.");
                }
            }
        }

        public static void Save(AppState state)
        {
            Directory.CreateDirectory(Root);
            lock (Gate) SaveToPath(StatePath, state);
        }

        internal static void SaveToPath(string path, AppState state)
        {
            if (state == null) throw new ArgumentNullException("state");
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            string temporary = path + ".new";
            try
            {
                List<Source> sources = state.Sources ?? new List<Source>();
                List<CatalogItem> items = state.Items ?? new List<CatalogItem>();
                List<string> favorites = state.FavoriteItemKeys ?? new List<string>();
                List<string> recents = state.RecentItemKeys ?? new List<string>();
                if (items.Count > MaxStoredItems) throw new InvalidDataException("O catálogo excede o limite local de 1.000.000 de itens.");
                if (favorites.Count > MaxStoredItems) throw new InvalidDataException("A lista de favoritos excede o limite local seguro.");
                using (FileStream stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(ChunkedMagic);
                    writer.Write(3);
                    WriteProtectedJson(writer, Json.Serialize(sources));
                    WriteProtectedJson(writer, Json.Serialize(favorites));
                    WriteProtectedJson(writer, Json.Serialize(recents));
                    writer.Write(items.Count);
                    int chunks = (items.Count + ChunkSize - 1) / ChunkSize;
                    writer.Write(chunks);
                    for (int offset = 0; offset < items.Count; offset += ChunkSize)
                    {
                        int count = Math.Min(ChunkSize, items.Count - offset);
                        List<CatalogItem> chunk = items.GetRange(offset, count);
                        writer.Write(count);
                        WriteProtectedJson(writer, Json.Serialize(chunk));
                    }
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                throw;
            }
        }

        internal static AppState LoadFromPath(string path)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] header = new byte[ChunkedMagic.Length];
                int read = stream.Read(header, 0, header.Length);
                if (read == header.Length && header.SequenceEqual(ChunkedMagic))
                    return LoadChunked(stream);
            }

            // Backward compatibility: previous releases stored one DPAPI-protected JSON object.
            byte[] protectedBytes = File.ReadAllBytes(path);
            byte[] clear = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            AppState legacy = Json.Deserialize<AppState>(Encoding.UTF8.GetString(clear));
            return legacy ?? new AppState();
        }

        private static AppState LoadChunked(Stream stream)
        {
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                int version = reader.ReadInt32();
                if (version != 2 && version != 3) throw new InvalidDataException("Versão do armazenamento local não suportada.");
                List<Source> sources = Json.Deserialize<List<Source>>(ReadProtectedJson(reader)) ?? new List<Source>();
                List<string> favorites = version >= 3
                    ? (Json.Deserialize<List<string>>(ReadProtectedJson(reader)) ?? new List<string>())
                    : new List<string>();
                List<string> recents = version >= 3
                    ? (Json.Deserialize<List<string>>(ReadProtectedJson(reader)) ?? new List<string>())
                    : new List<string>();
                int totalItems = reader.ReadInt32();
                int chunkCount = reader.ReadInt32();
                if (totalItems < 0 || totalItems > MaxStoredItems ||
                    chunkCount != (totalItems + ChunkSize - 1) / ChunkSize)
                    throw new InvalidDataException("Índice do catálogo local inválido.");

                List<CatalogItem> items = new List<CatalogItem>(totalItems);
                for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
                {
                    int expectedCount = Math.Min(ChunkSize, totalItems - items.Count);
                    int count = reader.ReadInt32();
                    if (count != expectedCount || count <= 0)
                        throw new InvalidDataException("Bloco do catálogo local inválido.");
                    List<CatalogItem> chunk = Json.Deserialize<List<CatalogItem>>(ReadProtectedJson(reader));
                    if (chunk == null || chunk.Count != count)
                        throw new InvalidDataException("Contagem de itens do bloco local inválida.");
                    items.AddRange(chunk);
                }
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    throw new InvalidDataException("O armazenamento local contém dados extras.");
                return new AppState {
                    Sources = sources, Items = items,
                    FavoriteItemKeys = favorites, RecentItemKeys = recents
                };
            }
        }

        private static void WriteProtectedJson(BinaryWriter writer, string json)
        {
            byte[] clear = Encoding.UTF8.GetBytes(json ?? "");
            byte[] protectedBytes = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
            if (protectedBytes.Length > MaxProtectedBlockBytes)
                throw new InvalidDataException("Um bloco do armazenamento local excedeu o limite seguro.");
            writer.Write(protectedBytes.Length);
            writer.Write(protectedBytes);
        }

        private static string ReadProtectedJson(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length <= 0 || length > MaxProtectedBlockBytes)
                throw new InvalidDataException("Tamanho de bloco do armazenamento local inválido.");
            byte[] protectedBytes = reader.ReadBytes(length);
            if (protectedBytes.Length != length) throw new EndOfStreamException();
            byte[] clear = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clear);
        }
    }

    internal static class SourceIdentity
    {
        public static bool Same(Source left, Source right)
        {
            if (left == null || right == null || !String.Equals(left.Kind, right.Kind, StringComparison.Ordinal)) return false;
            if (left.Kind == "XTREAM")
                return String.Equals(XtreamAddress(left.Address), XtreamAddress(right.Address), StringComparison.Ordinal) &&
                    String.Equals(left.UserName ?? "", right.UserName ?? "", StringComparison.Ordinal);
            if (left.Kind == "M3U_FILE")
            {
                try { return String.Equals(Path.GetFullPath(left.Address), Path.GetFullPath(right.Address), StringComparison.OrdinalIgnoreCase); }
                catch { return String.Equals(left.Address ?? "", right.Address ?? "", StringComparison.OrdinalIgnoreCase); }
            }
            // URL paths and query strings may contain case-sensitive access tokens.
            return String.Equals((left.Address ?? "").Trim(), (right.Address ?? "").Trim(), StringComparison.Ordinal);
        }

        private static string XtreamAddress(string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri)) return (address ?? "").Trim();
            string path = uri.AbsolutePath;
            if (path.EndsWith("/player_api.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "player_api.php".Length);
            else if (path.EndsWith("/get.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "get.php".Length);
            path = path.TrimEnd('/');
            return uri.Scheme.ToLowerInvariant() + "://" + uri.Authority.ToLowerInvariant() + path;
        }
    }

    internal static class AppDiagnostics
    {
        private static readonly string LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenaTV", "Windows", "logs");

        public static string Write(string stage, Exception exception, Source source = null, CatalogItem item = null, string note = null)
        {
            string detail = exception == null ? "" : Sanitize(exception.ToString(), source, item);
            if (!String.IsNullOrWhiteSpace(note)) detail += (detail.Length == 0 ? "" : Environment.NewLine) + Sanitize(note, source, item);
            string line = DateTime.UtcNow.ToString("o") + " [" + stage + "]" +
                (detail.Length == 0 ? "" : Environment.NewLine + detail) + Environment.NewLine;
            try
            {
                Directory.CreateDirectory(LogDirectory);
                string path = Path.Combine(LogDirectory, "xenatv-" + DateTime.UtcNow.ToString("yyyyMMdd") + ".log");
                File.AppendAllText(path, line, new UTF8Encoding(false));
                return path;
            }
            catch { return null; }
        }

        public static string SafeSummary(Exception exception, Source source = null, CatalogItem item = null)
        {
            CatalogRequestException request = exception as CatalogRequestException;
            if (request != null)
            {
                if (request.StatusCode.HasValue) return request.Operation + " respondeu HTTP " + (int)request.StatusCode.Value + " (" + request.StatusCode.Value + ").";
                WebException web = request.InnerException as WebException;
                if (web != null) return request.Operation + " falhou na conexão (" + web.Status + ").";
                return request.Operation + " falhou (" + request.GetType().Name + ").";
            }
            WebException webException = exception as WebException;
            if (webException != null)
            {
                HttpWebResponse response = webException.Response as HttpWebResponse;
                if (response != null) return "O servidor respondeu HTTP " + (int)response.StatusCode + " (" + response.StatusCode + ").";
                return "A conexão falhou (" + webException.Status + ").";
            }
            string safe = Sanitize(exception.Message, source, item).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (safe.Length > 300) safe = safe.Substring(0, 300) + "…";
            return safe.Length == 0 ? exception.GetType().Name : safe;
        }

        internal static string Sanitize(string value, Source source, CatalogItem item)
        {
            string result = value ?? "";
            if (source != null)
            {
                result = ReplaceSecret(result, source.Secret);
                result = ReplaceSecret(result, source.UserName);
                result = ReplaceSecret(result, source.Address);
                result = ReplaceSecret(result, source.Referer);
                result = ReplaceSecret(result, source.EpgAddress);
            }
            if (item != null)
            {
                result = ReplaceSecret(result, item.Url);
                result = ReplaceSecret(result, item.Referer);
                result = ReplaceSecret(result, item.UserAgent);
            }
            result = Regex.Replace(result, @"(?i)(https?://)[^/@\s:]+:[^/@\s]+@", "$1[REDACTED]@");
            result = Regex.Replace(result, @"(?i)([?&](?:username|user|password|pass|token|auth|api[_-]?key|key)=)[^&#\s]+", "$1[REDACTED]");
            result = Regex.Replace(result, @"(?i)(/(?:live|movie|series)/)[^/\s]+/[^/\s]+/", "$1[REDACTED]/[REDACTED]/");
            return result;
        }

        private static string ReplaceSecret(string text, string secret)
        {
            return String.IsNullOrEmpty(secret) ? text : text.Replace(secret, "[REDACTED]");
        }
    }

    internal sealed class CatalogRequestException : Exception
    {
        public string Operation { get; private set; }
        public HttpStatusCode? StatusCode { get; private set; }
        public CatalogRequestException(string operation, HttpStatusCode? statusCode, Exception inner)
            : base(operation + " falhou.", inner)
        {
            Operation = operation;
            StatusCode = statusCode;
        }
    }

    internal sealed class EpgProgram
    {
        public string ChannelId { get; set; }
        public DateTime StartUtc { get; set; }
        public DateTime StopUtc { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
    }

    internal static class EpgCatalog
    {
        private const long MaxDocumentCharacters = 64L * 1024L * 1024L;
        private const int MaxProgramsPerChannel = 40;
        private const int MaxProgramsTotal = 200000;

        public static Dictionary<string, List<EpgProgram>> Load(IEnumerable<Source> sources, CancellationToken cancellationToken)
        {
            Dictionary<string, List<EpgProgram>> merged = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            foreach (Source source in sources ?? Enumerable.Empty<Source>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source == null || String.IsNullOrWhiteSpace(source.EpgAddress)) continue;
                try
                {
                    Uri uri;
                    if (!Uri.TryCreate(source.EpgAddress.Trim(), UriKind.Absolute, out uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        throw new InvalidDataException("O endereço XMLTV precisa usar HTTP ou HTTPS.");

                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
                    request.Method = "GET";
                    request.Timeout = 15000;
                    request.ReadWriteTimeout = 15000;
                    request.AllowAutoRedirect = true;
                    request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    request.UserAgent = String.IsNullOrWhiteSpace(source.UserAgent)
                        ? "XenaTV-Windows/0.1" : source.UserAgent;
                    if (!String.IsNullOrWhiteSpace(source.Referer))
                    {
                        Uri refererUri;
                        if (Uri.TryCreate(source.Referer, UriKind.Absolute, out refererUri) &&
                            (refererUri.Scheme == Uri.UriSchemeHttp || refererUri.Scheme == Uri.UriSchemeHttps))
                            request.Referer = refererUri.AbsoluteUri;
                    }
                    using (CancellationTokenRegistration registration = cancellationToken.Register(delegate { try { request.Abort(); } catch { } }))
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new InvalidDataException("A fonte XMLTV respondeu HTTP " + (int)response.StatusCode + ".");
                        if (response.ContentLength > MaxDocumentCharacters)
                            throw new InvalidDataException("O arquivo XMLTV excede o limite de 64 MiB.");
                        using (Stream epgStream = response.GetResponseStream())
                        {
                            Dictionary<string, List<EpgProgram>> feed = Parse(epgStream, cancellationToken);
                            foreach (KeyValuePair<string, List<EpgProgram>> entry in feed)
                            {
                                List<EpgProgram> destination;
                                if (!merged.TryGetValue(entry.Key, out destination))
                                {
                                    destination = new List<EpgProgram>();
                                    merged.Add(entry.Key, destination);
                                }
                                foreach (EpgProgram program in entry.Value)
                                {
                                    if (destination.Count >= MaxProgramsPerChannel) break;
                                    destination.Add(program);
                                }
                            }
                        }

                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AppDiagnostics.Write("epg-load", ex, source, null, "XMLTV não carregado; a programação desta fonte ficará indisponível.");
                }
            }

            foreach (List<EpgProgram> programs in merged.Values)
                programs.Sort((left, right) => left.StartUtc.CompareTo(right.StartUtc));
            return merged;
        }

        private static XmlReaderSettings CreateReaderSettings()
        {
            return new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDocumentCharacters,
                MaxCharactersFromEntities = 1024,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                CloseInput = false
            };
        }

        public static Dictionary<string, List<EpgProgram>> Parse(Stream input, CancellationToken cancellationToken)
        {
            if (input == null) throw new ArgumentNullException("input");
            using (XmlReader reader = XmlReader.Create(input, CreateReaderSettings()))
                return ParseReader(reader, cancellationToken);
        }

        public static Dictionary<string, List<EpgProgram>> Parse(TextReader input, CancellationToken cancellationToken)
        {
            if (input == null) throw new ArgumentNullException("input");
            using (XmlReader reader = XmlReader.Create(input, CreateReaderSettings()))
                return ParseReader(reader, cancellationToken);
        }

        private static Dictionary<string, List<EpgProgram>> ParseReader(XmlReader reader, CancellationToken cancellationToken)
        {
            Dictionary<string, List<EpgProgram>> programs = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            DateTime now = DateTime.UtcNow;
            DateTime earliest = now.AddHours(-12);
            DateTime latest = now.AddHours(48);
            int total = 0;

            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element || !String.Equals(reader.LocalName, "programme", StringComparison.OrdinalIgnoreCase))
                    continue;

                string channel = reader.GetAttribute("channel") ?? "";
                DateTime startUtc, stopUtc;
                bool validStart = TryParseTimestamp(reader.GetAttribute("start"), out startUtc);
                bool validStop = TryParseTimestamp(reader.GetAttribute("stop"), out stopUtc);
                string title = "";
                string description = "";

                using (XmlReader subtree = reader.ReadSubtree())
                {
                    subtree.Read();
                    while (subtree.Read())
                    {
                        if (subtree.NodeType != XmlNodeType.Element) continue;
                        if (String.Equals(subtree.LocalName, "title", StringComparison.OrdinalIgnoreCase))
                        {
                            string language = subtree.GetAttribute("lang") ?? "";
                            string value = subtree.ReadElementContentAsString().Trim();
                            if (title.Length == 0 || language.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
                                title = value;
                        }
                        else if (String.Equals(subtree.LocalName, "desc", StringComparison.OrdinalIgnoreCase))
                        {
                            string value = subtree.ReadElementContentAsString().Trim();
                            if (description.Length == 0) description = value;
                        }
                    }
                }

                if (!validStart || !validStop || String.IsNullOrWhiteSpace(channel) ||
                    stopUtc <= startUtc || stopUtc < earliest || startUtc > latest || String.IsNullOrWhiteSpace(title))
                    continue;

                List<EpgProgram> channelPrograms;
                if (!programs.TryGetValue(channel, out channelPrograms))
                {
                    channelPrograms = new List<EpgProgram>();
                    programs.Add(channel, channelPrograms);
                }
                if (channelPrograms.Count < MaxProgramsPerChannel)
                {
                    channelPrograms.Add(new EpgProgram {
                        ChannelId = channel, StartUtc = startUtc, StopUtc = stopUtc,
                        Title = title, Description = description
                    });
                    total++;
                    if (total >= MaxProgramsTotal) break;
                }
            }
            return programs;
        }

        private static bool TryParseTimestamp(string raw, out DateTime utc)
        {
            utc = DateTime.MinValue;
            Match match = Regex.Match(raw ?? "", @"^\s*(\d{14})(?:\s*([+-])(\d{2}):?(\d{2}))?\s*$");
            if (!match.Success) return false;
            DateTime wallClock;
            if (!DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out wallClock)) return false;
            int offsetMinutes = 0;
            if (match.Groups[2].Success)
            {
                int hours, minutes;
                if (!Int32.TryParse(match.Groups[3].Value, out hours) ||
                    !Int32.TryParse(match.Groups[4].Value, out minutes) || hours > 14 || minutes > 59) return false;
                offsetMinutes = (hours * 60 + minutes) * (match.Groups[2].Value == "+" ? 1 : -1);
            }
            utc = DateTime.SpecifyKind(wallClock.AddMinutes(-offsetMinutes), DateTimeKind.Utc);
            return true;
        }
    }

    internal static class CatalogMerge
    {
        public static AppState ReplaceEpisodes(AppState state, string sourceId, string parentId, IList<CatalogItem> episodes)
        {
            return new AppState {
                Sources = state.Sources.ToList(),
                Items = state.Items.Where(item =>
                    !String.Equals(item.SourceId, sourceId, StringComparison.Ordinal) ||
                    !String.Equals(item.ParentId, parentId, StringComparison.Ordinal)).Concat(episodes).ToList(),
                FavoriteItemKeys = (state.FavoriteItemKeys ?? new List<string>()).ToList(),
                RecentItemKeys = (state.RecentItemKeys ?? new List<string>()).ToList()
            };
        }
    }

    internal static class CatalogReclassification
    {
        private static readonly HashSet<string> AllowedTypes = new HashSet<string>(new[] { "Live", "Movie", "Episode" }, StringComparer.Ordinal);

        public static AppState ChangeType(AppState state, CatalogItem selected, string newType)
        {
            if (state == null || selected == null) throw new ArgumentNullException();
            if (!AllowedTypes.Contains(newType ?? "")) throw new InvalidOperationException("Tipo de catálogo inválido.");

            int selectedIndex = -1;
            for (int i = 0; i < state.Items.Count; i++)
            {
                if (Object.ReferenceEquals(state.Items[i], selected))
                {
                    selectedIndex = i;
                    break;
                }
            }
            if (selectedIndex < 0)
            {
                selectedIndex = state.Items.FindIndex(item =>
                    String.Equals(item.SourceId, selected.SourceId, StringComparison.Ordinal) &&
                    String.Equals(item.Id, selected.Id, StringComparison.Ordinal) &&
                    String.Equals(item.Url, selected.Url, StringComparison.Ordinal));
            }
            if (selectedIndex < 0) throw new InvalidOperationException("O item selecionado não pertence mais ao catálogo atual.");

            List<CatalogItem> copy = state.Items.Select(item => new CatalogItem {
                Id = item.Id, SourceId = item.SourceId, Name = item.Name, Type = item.Type,
                Category = item.Category, Url = item.Url, TvgId = item.TvgId, Logo = item.Logo,
                UserAgent = item.UserAgent, Referer = item.Referer, ProviderId = item.ProviderId,
                ParentId = item.ParentId, Season = item.Season, Episode = item.Episode
            }).ToList();
            copy[selectedIndex].Type = newType;
            return new AppState {
                Sources = state.Sources.ToList(), Items = copy,
                FavoriteItemKeys = (state.FavoriteItemKeys ?? new List<string>()).ToList(),
                RecentItemKeys = (state.RecentItemKeys ?? new List<string>()).ToList()
            };
        }
    }

    internal static class CatalogImport
    {
        static CatalogImport()
        {
            // .NET Framework 4.8 can inherit outdated SCHANNEL defaults on older Windows installs.
            // Keep existing protocols enabled while adding TLS 1.2 for modern HTTPS IPTV providers.
            ServicePointManager.SecurityProtocol = ServicePointManager.SecurityProtocol | SecurityProtocolType.Tls12;
            ServicePointManager.Expect100Continue = false;
        }

        internal static bool IsTls12Enabled()
        {
            return (ServicePointManager.SecurityProtocol & SecurityProtocolType.Tls12) != 0;
        }

        private const int MaxItems = 1000000;
        private const int MaxResponseBytes = 100 * 1024 * 1024;
        private const int MaxM3uResponseBytes = 512 * 1024 * 1024;
        private const int MaxM3uLineChars = 1024 * 1024;
        private static readonly Regex Attribute = new Regex(@"([\w-]+)=""([^""]*)""", RegexOptions.Compiled);
        private static readonly Regex EpisodePattern = new Regex(@"(?:^|[^A-Z0-9])(?:S(\d{1,2})E(\d{1,3})|(\d{1,2})x(\d{1,3}))(?:[^0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<CatalogItem> Import(Source source)
        {
            return Import(source, CancellationToken.None, null);
        }

        public static List<CatalogItem> Import(Source source, CancellationToken cancellationToken, Action<int> progress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Kind == "M3U_FILE")
            {
                using (FileStream file = new FileStream(source.Address, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (LimitedReadStream limited = new LimitedReadStream(file, MaxM3uResponseBytes))
                using (StreamReader reader = new StreamReader(limited, Encoding.UTF8, true))
                    return ParseM3u(reader, source, cancellationToken, progress);
            }
            if (source.Kind == "M3U_URL")
            {
                RequireHttpUri(source.Address, "A URL da playlist remota");
                return GetM3uItems(source.Address, source, cancellationToken, progress);
            }
            if (source.Kind == "XTREAM") return ImportXtream(source, cancellationToken, progress);
            throw new InvalidOperationException("Tipo de fonte não suportado.");
        }

        public static List<CatalogItem> ParseM3u(string text, Source source)
        {
            return ParseM3u(text, source, CancellationToken.None, null);
        }

        public static List<CatalogItem> ParseM3u(string text, Source source, CancellationToken cancellationToken, Action<int> progress)
        {
            using (StringReader reader = new StringReader(text ?? ""))
                return ParseM3u(reader, source, cancellationToken, progress);
        }

        private static List<CatalogItem> ParseM3u(TextReader reader, Source source)
        {
            return ParseM3u(reader, source, CancellationToken.None, null);
        }

        private sealed class BoundedLineReader
        {
            private readonly TextReader _reader;
            private readonly int _maxChars;
            private readonly char[] _buffer = new char[4096];
            private int _position;
            private int _length;
            private bool _skipLineFeed;

            public BoundedLineReader(TextReader reader, int maxChars)
            {
                if (reader == null) throw new ArgumentNullException("reader");
                if (maxChars <= 0) throw new ArgumentOutOfRangeException("maxChars");
                _reader = reader;
                _maxChars = maxChars;
            }

            public string ReadLine()
            {
                StringBuilder line = new StringBuilder();
                while (true)
                {
                    if (_position >= _length)
                    {
                        _length = _reader.Read(_buffer, 0, _buffer.Length);
                        _position = 0;
                        if (_length == 0) return line.Length == 0 ? null : line.ToString();
                    }

                    char value = _buffer[_position++];
                    if (_skipLineFeed)
                    {
                        _skipLineFeed = false;
                        if (value == '\n') continue;
                    }
                    if (value == '\r') { _skipLineFeed = true; return line.ToString(); }
                    if (value == '\n') return line.ToString();
                    if (line.Length >= _maxChars)
                        throw new InvalidDataException("A playlist contém uma linha maior que 1 MiB e foi interrompida por segurança.");
                    line.Append(value);
                }
            }
        }

        private static List<CatalogItem> ParseM3u(TextReader reader, Source source, CancellationToken cancellationToken, Action<int> progress)
        {
            List<CatalogItem> items = new List<CatalogItem>();
            BoundedLineReader boundedReader = new BoundedLineReader(reader, MaxM3uLineChars);
            string name = null, group = "", tvgId = "", logo = "", userAgent = source.UserAgent, referer = source.Referer;
            string raw;
            while ((raw = boundedReader.ReadLine()) != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string line = raw.Trim();
                if (line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) && String.IsNullOrWhiteSpace(source.EpgAddress))
                {
                    foreach (Match headerAttribute in Attribute.Matches(line))
                    {
                        string attributeName = headerAttribute.Groups[1].Value;
                        if (!attributeName.Equals("url-tvg", StringComparison.OrdinalIgnoreCase) &&
                            !attributeName.Equals("x-tvg-url", StringComparison.OrdinalIgnoreCase) &&
                            !attributeName.Equals("tvg-url", StringComparison.OrdinalIgnoreCase) &&
                            !attributeName.Equals("epg-url", StringComparison.OrdinalIgnoreCase)) continue;
                        string epgAddress = headerAttribute.Groups[2].Value.Trim();
                        Uri epgUri;
                        if (!Uri.TryCreate(epgAddress, UriKind.Absolute, out epgUri))
                        {
                            Uri playlistUri;
                            if (source.Kind == "M3U_URL" && Uri.TryCreate(source.Address, UriKind.Absolute, out playlistUri))
                                Uri.TryCreate(playlistUri, epgAddress, out epgUri);
                        }
                        if (epgUri != null && (epgUri.Scheme == Uri.UriSchemeHttp || epgUri.Scheme == Uri.UriSchemeHttps))
                            source.EpgAddress = epgUri.AbsoluteUri;
                        if (!String.IsNullOrWhiteSpace(source.EpgAddress)) break;
                    }
                }
                if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = FindExtinfSeparator(line);
                    string metadata = comma >= 0 ? line.Substring(0, comma) : line;
                    name = comma >= 0 ? line.Substring(comma + 1).Trim() : "Item sem título";
                    IDictionary<string, string> attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Match match in Attribute.Matches(metadata)) attrs[match.Groups[1].Value] = match.Groups[2].Value;
                    group = attrs.ContainsKey("group-title") ? attrs["group-title"] : "";
                    tvgId = attrs.ContainsKey("tvg-id") ? attrs["tvg-id"] : "";
                    logo = attrs.ContainsKey("tvg-logo") ? attrs["tvg-logo"] : "";
                    userAgent = source.UserAgent;
                    referer = source.Referer;
                }
                else if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
                {
                    string option = line.Substring(11);
                    int equals = option.IndexOf('=');
                    if (equals > 0)
                    {
                        string key = option.Substring(0, equals).Trim();
                        string value = option.Substring(equals + 1).Trim();
                        if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase)) userAgent = value;
                        if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase)) referer = value;
                    }
                }
                else if (line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal) && name != null)
                {
                    if (items.Count >= MaxItems)
                        throw new InvalidDataException("A playlist excede o limite de 1.000.000 de itens.");
                    string uri = ResolveMediaAddress(line, source);
                    string type = InferM3uType(group, name, uri);
                    string id = !String.IsNullOrWhiteSpace(tvgId)
                        ? Hash(source.Id + "|tvg|" + tvgId)
                        : Hash(source.Id + "|url|" + uri);
                    items.Add(new CatalogItem {
                        Id = id, SourceId = source.Id, Name = name, Type = type,
                        Category = String.IsNullOrWhiteSpace(group) ? "Sem categoria" : group,
                        Url = uri, TvgId = tvgId, Logo = logo,
                        UserAgent = userAgent, Referer = referer
                    });
                    name = null;
                    if (progress != null && items.Count % 5000 == 0) progress(items.Count);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            AddM3uSeriesContainers(items, source, cancellationToken);
            if (progress != null) progress(items.Count);
            return items;
        }

        private static void AddM3uSeriesContainers(List<CatalogItem> items, Source source, CancellationToken cancellationToken)
        {
            Dictionary<string, CatalogItem> seriesByKey = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
            int originalCount = items.Count;
            for (int i = 0; i < originalCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CatalogItem episode = items[i];
                if (episode == null || episode.Type != "Episode") continue;
                Match match = EpisodePattern.Match(episode.Name ?? "");
                if (!match.Success) continue;
                string seriesName = (episode.Name ?? "").Substring(0, match.Index)
                    .Trim(' ', '-', '–', '—', '_', ':', '|', '.');
                string category = String.IsNullOrWhiteSpace(episode.Category) ? "Sem categoria" : episode.Category;
                if (String.IsNullOrWhiteSpace(seriesName))
                {
                    string normalizedCategory = category.Trim().ToLowerInvariant();
                    if (normalizedCategory == "series" || normalizedCategory == "séries" ||
                        normalizedCategory == "serie" || normalizedCategory == "série" ||
                        normalizedCategory == "episodes" || normalizedCategory == "episódios" ||
                        normalizedCategory == "episode" || normalizedCategory == "episódio" ||
                        normalizedCategory == "anime" || normalizedCategory == "animes" ||
                        normalizedCategory == "dorama" || normalizedCategory == "doramas" ||
                        normalizedCategory == "sem categoria" || normalizedCategory == "diversos")
                        continue;
                    seriesName = category;
                }
                string key = category + "\n" + seriesName;
                CatalogItem series;
                if (!seriesByKey.TryGetValue(key, out series))
                {
                    if (items.Count + seriesByKey.Count >= MaxItems)
                        throw new InvalidDataException("O catálogo excede o limite de 1.000.000 de itens após agrupar séries M3U.");
                    string id = Hash(source.Id + "|m3u-series|" + key);
                    series = new CatalogItem {
                        Id = id, SourceId = source.Id, Name = seriesName, Type = "Series",
                        Category = category, Url = "", ProviderId = id, Logo = episode.Logo
                    };
                    seriesByKey.Add(key, series);
                }
                episode.ParentId = series.ProviderId;
            }
            items.AddRange(seriesByKey.Values);
        }

        private static int FindExtinfSeparator(string line)
        {
            bool insideQuotes = false;
            for (int i = 0; i < (line ?? "").Length; i++)
            {
                char current = line[i];
                if (current == '"') insideQuotes = !insideQuotes;
                else if (current == ',' && !insideQuotes) return i;
            }
            return -1;
        }

        private static string InferM3uType(string group, string name, string uri)
        {
            string groupText = (group ?? "").ToLowerInvariant();
            string nameText = (name ?? "").ToLowerInvariant();
            string text = groupText + " " + nameText;
            Match episode = EpisodePattern.Match(name ?? "");
            if (episode.Success || HasAny(nameText, "episódio", "episode", "temporada", "season"))
                return "Episode";

            string path = "";
            string extension = "";
            try
            {
                Uri media = new Uri(uri);
                path = media.AbsolutePath.ToLowerInvariant();
                extension = Path.GetExtension(path).ToLowerInvariant();
            }
            catch { }

            // Alguns provedores usam URLs sem extensão e nomes de grupos genéricos.
            // Os segmentos da rota são uma pista mais confiável nesses casos.
            if (path.Contains("/movie/") || path.Contains("/movies/") || path.Contains("/vod/")) return "Movie";
            if (path.Contains("/series/")) return "Episode";
            if (path.Contains("/live/")) return "Live";

            if (HasAny(groupText, "série", "series", "serie", "seriado", "tv show", "tv shows",
                "anime", "animes", "dorama", "doramas", "novela", "novelas"))
                return "Episode";
            if (HasAny(text, "filme", "filmes", "movie", "movies", "vod", "cinema", "longa-metragem")) return "Movie";
            if (HasAny(text, "ao vivo", "live", "canais", "channel", "tv", "esporte", "news")) return "Live";
            if (extension == ".m3u8" || extension == ".ts" || extension == ".m2ts") return "Live";
            if (extension == ".mp4" || extension == ".mkv" || extension == ".avi" || extension == ".mov" || extension == ".webm" || extension == ".m4v") return "Movie";
            return "Unknown";
        }

        private static bool HasAny(string text, params string[] words)
        {
            foreach (string word in words) if (text.Contains(word)) return true;
            return false;
        }

        private static string ResolveMediaAddress(string value, Source source)
        {
            Uri uri;
            if (source.Kind == "M3U_URL")
            {
                Uri playlist = RequireHttpUri(source.Address, "A URL da playlist remota");
                if (Uri.TryCreate(value, UriKind.Absolute, out uri))
                {
                    if (IsHttpUri(uri)) return value.Trim();
                    throw new InvalidDataException("Playlist remota contém uma entrada com esquema não permitido.");
                }
                Uri resolved;
                if (!Uri.TryCreate(playlist, value, out resolved) || !IsHttpUri(resolved))
                    throw new InvalidDataException("Playlist remota contém uma entrada que não resolve para HTTP ou HTTPS.");
                return resolved.OriginalString;
            }
            if (source.Kind == "M3U_FILE")
            {
                string root = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(source.Address)));
                string localPath;
                bool relativePath = true;
                if (Uri.TryCreate(value, UriKind.Absolute, out uri))
                {
                    if (!uri.IsFile)
                    {
                        if (IsHttpUri(uri)) return value.Trim();
                        throw new InvalidDataException("Playlist local contém um esquema de mídia não permitido.");
                    }
                    relativePath = false;
                    localPath = uri.LocalPath;
                }
                else
                {
                    relativePath = !Path.IsPathRooted(value);
                    localPath = relativePath ? Path.Combine(root, value) : value;
                }
                localPath = Path.GetFullPath(localPath);
                string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (relativePath && !localPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(localPath, root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Playlist local tenta acessar mídia fora da pasta da playlist.");
                return localPath;
            }
            throw new InvalidDataException("A origem da playlist não permite resolver endereços de mídia.");
        }

        private static List<CatalogItem> ImportXtream(Source source, CancellationToken cancellationToken, Action<int> progress)
        {
            object auth = GetJson(BuildApiUri(source, null), source, cancellationToken);
            IDictionary<string, object> root = AsDictionary(auth);
            IDictionary<string, object> userInfo = AsDictionary(Get(root, "user_info"));
            object authFlag = Get(userInfo, "auth");
            if (authFlag != null && Convert.ToString(authFlag) == "0") throw new InvalidOperationException("Autenticação recusada.");

            IDictionary<string, string> liveCategories = CategoryMap(GetJson(BuildApiUri(source, "get_live_categories"), source, cancellationToken));
            IDictionary<string, string> vodCategories = CategoryMap(GetJson(BuildApiUri(source, "get_vod_categories"), source, cancellationToken));
            IDictionary<string, string> seriesCategories = CategoryMap(GetJson(BuildApiUri(source, "get_series_categories"), source, cancellationToken));
            List<CatalogItem> result = new List<CatalogItem>();
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_live_streams"), source, cancellationToken), liveCategories, "Live", "live", cancellationToken, progress);
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_vod_streams"), source, cancellationToken), vodCategories, "Movie", "movie", cancellationToken, progress);
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_series"), source, cancellationToken), seriesCategories, "Series", "series", cancellationToken, progress);
            if (result.Count > MaxItems) throw new InvalidDataException("O catálogo excede o limite de 1.000.000 de itens.");
            return result;
        }

        public static List<CatalogItem> ParseXtreamFixture(string liveJson, string liveCatsJson, string vodJson, string vodCatsJson, string seriesJson, string seriesCatsJson, Source source)
        {
            List<CatalogItem> result = new List<CatalogItem>();
            AppendXtreamRows(result, source, Json().DeserializeObject(liveJson), CategoryMap(Json().DeserializeObject(liveCatsJson)), "Live", "live");
            AppendXtreamRows(result, source, Json().DeserializeObject(vodJson), CategoryMap(Json().DeserializeObject(vodCatsJson)), "Movie", "movie");
            AppendXtreamRows(result, source, Json().DeserializeObject(seriesJson), CategoryMap(Json().DeserializeObject(seriesCatsJson)), "Series", "series");
            return result;
        }

        public static List<CatalogItem> ParseEpisodesFixture(string json, Source source, string seriesId, string seriesName)
        {
            return ParseEpisodes(Json().DeserializeObject(json), source, seriesId, seriesName, CancellationToken.None);
        }

        public static List<CatalogItem> LoadEpisodes(Source source, string seriesId, string seriesName)
        {
            return LoadEpisodes(source, seriesId, seriesName, CancellationToken.None);
        }

        public static List<CatalogItem> LoadEpisodes(Source source, string seriesId, string seriesName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object response = GetJson(BuildApiUri(source, "get_series_info", "series_id=" + Uri.EscapeDataString(seriesId)), source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return ParseEpisodes(response, source, seriesId, seriesName, cancellationToken);
        }

        private static List<CatalogItem> ParseEpisodes(object response, Source source, string seriesId, string seriesName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IDictionary<string, object> root = AsDictionary(response);
            IDictionary<string, object> info = AsDictionary(Get(root, "info"));
            string category = Value(Get(info, "category_name"), "Séries");
            IDictionary<string, object> seasons = AsDictionary(Get(root, "episodes"));
            List<CatalogItem> result = new List<CatalogItem>();
            foreach (KeyValuePair<string, object> season in seasons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int seasonNumber;
                Int32.TryParse(season.Key, out seasonNumber);
                foreach (object row in Rows(season.Value))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IDictionary<string, object> data = AsDictionary(row);
                    string id = Value(Get(data, "id"), "");
                    string episodeName = Value(Get(data, "title"), "Episódio " + Value(Get(data, "episode_num"), ""));
                    string ext = Value(Get(data, "container_extension"), "ts");
                    string episodeNumberText = Value(Get(data, "episode_num"), "0");
                    int episodeNumber; Int32.TryParse(episodeNumberText, out episodeNumber);
                    string direct = Value(Get(data, "direct_source"), "");
                    string url = !String.IsNullOrWhiteSpace(direct)
                        ? ValidateHttpAddress(direct, "A URL direta do episódio")
                        : BuildStreamUri(source, "series", id, ext);
                    if (result.Count >= MaxItems)
                        throw new InvalidDataException("A série excede o limite de 1.000.000 de episódios.");
                    result.Add(new CatalogItem {
                        Id = Hash(source.Id + "|episode|" + seriesId + "|" + id), SourceId = source.Id,
                        Name = seriesName + " · T" + seasonNumber.ToString("00") + "E" + episodeNumber.ToString("00") + " · " + episodeName,
                        Type = "Episode", Category = category, Url = url, ProviderId = id, ParentId = seriesId,
                        Season = seasonNumber, Episode = episodeNumber, UserAgent = source.UserAgent, Referer = source.Referer
                    });
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private static void AppendXtreamRows(List<CatalogItem> output, Source source, object payload, IDictionary<string, string> categories, string type, string path,
            CancellationToken cancellationToken = default(CancellationToken), Action<int> progress = null)
        {
            foreach (object row in Rows(payload))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IDictionary<string, object> data = AsDictionary(row);
                string providerId = Value(Get(data, type == "Series" ? "series_id" : "stream_id"), "");
                if (String.IsNullOrWhiteSpace(providerId)) continue;
                string name = Value(Get(data, "name"), type + " " + providerId);
                string categoryId = Value(Get(data, "category_id"), "");
                string category;
                if (!categories.TryGetValue(categoryId, out category)) category = "Sem categoria";
                string ext = Value(Get(data, "container_extension"), type == "Live" ? "ts" : "mp4");
                string url = type == "Series" ? "" : BuildStreamUri(source, path, providerId, ext);
                string logo = Value(Get(data, type == "Series" ? "cover" : "stream_icon"), "");
                string epgChannelId = Value(Get(data, "epg_channel_id"), "");
                if (output.Count >= MaxItems)
                    throw new InvalidDataException("O catálogo excede o limite de 1.000.000 de itens.");
                output.Add(new CatalogItem {
                    Id = Hash(source.Id + "|" + type + "|" + providerId), SourceId = source.Id,
                    Name = name, Type = type, Category = category, Url = url, Logo = logo, TvgId = epgChannelId,
                    ProviderId = providerId, UserAgent = source.UserAgent, Referer = source.Referer
                });
                if (progress != null && output.Count % 5000 == 0) progress(output.Count);
            }
            if (progress != null) progress(output.Count);
        }

        private static IDictionary<string, string> CategoryMap(object payload)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (object row in Rows(payload))
            {
                IDictionary<string, object> item = AsDictionary(row);
                string id = Value(Get(item, "category_id"), "");
                string name = Value(Get(item, "category_name"), "Sem categoria");
                if (id.Length > 0) map[id] = name;
            }
            return map;
        }

        private static Uri BuildApiUri(Source source, string action, string extra = null)
        {
            Uri root = ApiRoot(source);
            string path = root.AbsolutePath.TrimEnd('/') + "/player_api.php";
            StringBuilder query = new StringBuilder();
            query.Append("username=").Append(Uri.EscapeDataString(source.UserName ?? ""));
            query.Append("&password=").Append(Uri.EscapeDataString(source.Secret ?? ""));
            if (!String.IsNullOrEmpty(action)) query.Append("&action=").Append(Uri.EscapeDataString(action));
            if (!String.IsNullOrEmpty(extra)) query.Append("&").Append(extra);
            UriBuilder builder = new UriBuilder(root) { Path = path, Query = query.ToString(), Fragment = "" };
            return builder.Uri;
        }

        internal static string BuildStreamUri(Source source, string kind, string id, string extension)
        {
            Uri root = ApiRoot(source);
            string rootPath = root.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
            string path = "/" + (rootPath.Length == 0 ? "" : rootPath + "/") + kind + "/" +
                Uri.EscapeDataString(source.UserName ?? "") + "/" +
                Uri.EscapeDataString(source.Secret ?? "") + "/" +
                Uri.EscapeDataString(id) + "." + Uri.EscapeDataString(extension);
            return root.Scheme + "://" + root.Authority + path;
        }

        private static Uri ApiRoot(Source source)
        {
            Uri input = RequireHttpUri(source.Address, "O servidor Xtream");
            string path = input.AbsolutePath;
            if (path.EndsWith("/player_api.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "player_api.php".Length);
            else if (path.EndsWith("/get.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "get.php".Length);
            if (!path.EndsWith("/", StringComparison.Ordinal)) path += "/";
            return new UriBuilder(input) { Path = path, Query = "", Fragment = "" }.Uri;
        }

        internal static Source ForM3uResponse(Source source, Uri responseUri)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (responseUri == null || !responseUri.IsAbsoluteUri || !IsHttpUri(responseUri)) return source;
            return new Source {
                Id = source.Id, Name = source.Name, Kind = source.Kind, Address = responseUri.AbsoluteUri,
                UserName = source.UserName, Secret = source.Secret, UserAgent = source.UserAgent, Referer = source.Referer
            };
        }

        private static List<CatalogItem> GetM3uItems(string url, Source source, CancellationToken cancellationToken, Action<int> progress)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                HttpWebRequest request = CreateRequest(url, source);
                using (CancellationTokenRegistration registration = cancellationToken.Register(request.Abort))
                using (WebResponse response = request.GetResponse())
                using (Stream stream = response.GetResponseStream())
                using (Stream limited = new LimitedReadStream(stream, MaxM3uResponseBytes))
                using (StreamReader reader = new StreamReader(limited, Encoding.UTF8, true))
                    return ParseM3u(reader, ForM3uResponse(source, response.ResponseUri), cancellationToken, progress);
            }
            catch (WebException ex)
            {
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                HttpWebResponse response = ex.Response as HttpWebResponse;
                throw new CatalogRequestException("Playlist M3U", response == null ? (HttpStatusCode?)null : response.StatusCode, ex);
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw;
            }
        }

        internal sealed class LimitedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private long _read;
            public LimitedReadStream(Stream inner, long limit)
            {
                if (inner == null) throw new ArgumentNullException("inner");
                if (limit < 0) throw new ArgumentOutOfRangeException("limit");
                _inner = inner; _limit = limit;
            }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (buffer == null) throw new ArgumentNullException("buffer");
                if (offset < 0) throw new ArgumentOutOfRangeException("offset");
                if (count < 0) throw new ArgumentOutOfRangeException("count");
                if (buffer.Length - offset < count) throw new ArgumentException("Offset e count excedem o tamanho do buffer.");
                if (count == 0) return 0;
                int allowed = (int)Math.Min(count, _limit - _read + 1);
                if (allowed <= 0) throw new InvalidDataException("A resposta excedeu o limite local de 512 MB.");
                int countRead = _inner.Read(buffer, offset, allowed);
                _read += countRead;
                if (_read > _limit) throw new InvalidDataException("A resposta excedeu o limite local de 512 MB.");
                return countRead;
            }
            public override int ReadByte()
            {
                int value = _inner.ReadByte();
                if (value >= 0 && ++_read > _limit) throw new InvalidDataException("A resposta excedeu o limite local de 512 MB.");
                return value;
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        internal static bool VerifyLimitedReadStreamContract()
        {
            MemoryStream inner = new MemoryStream(new byte[] { 1, 2, 3 });
            LimitedReadStream limited = new LimitedReadStream(inner, 2);
            byte[] buffer = new byte[4];
            bool zeroRead = limited.Read(buffer, 0, 0) == 0;
            bool boundaryRead = limited.Read(buffer, 0, 2) == 2;
            bool overflowRejected = false;
            try { limited.ReadByte(); }
            catch (InvalidDataException) { overflowRejected = true; }
            limited.Dispose();
            return zeroRead && boundaryRead && overflowRejected && !inner.CanRead;
        }

        private static object GetJson(Uri url, Source source, CancellationToken cancellationToken = default(CancellationToken))
        {
            string operation = "Xtream player_api.php";
            Match action = Regex.Match(url.Query ?? "", @"(?:\?|&)action=([^&]*)", RegexOptions.IgnoreCase);
            if (action.Success)
            {
                string actionName;
                try { actionName = Uri.UnescapeDataString(action.Groups[1].Value); }
                catch { actionName = "ação"; }
                operation += " · " + actionName;
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                HttpWebRequest request = CreateRequest(url.ToString(), source);
                using (CancellationTokenRegistration registration = cancellationToken.Register(request.Abort))
                using (WebResponse response = request.GetResponse())
                using (Stream stream = response.GetResponseStream())
                using (MemoryStream buffer = ReadLimited(stream, MaxResponseBytes))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Json().DeserializeObject(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length)));
                }
            }
            catch (WebException ex)
            {
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                HttpWebResponse response = ex.Response as HttpWebResponse;
                throw new CatalogRequestException(operation, response == null ? (HttpStatusCode?)null : response.StatusCode, ex);
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw;
            }
        }

        internal static HttpWebRequest CreateRequest(string url, Source source)
        {
            Uri requestUri = RequireHttpUri(url, "O endereço da requisição");
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(requestUri);
            request.Method = "GET";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            request.UserAgent = !String.IsNullOrWhiteSpace(source == null ? null : source.UserAgent)
                ? source.UserAgent : "XenaTV-Windows/0.1";
            if (source != null && !String.IsNullOrWhiteSpace(source.Referer)) request.Referer = source.Referer;
            return request;
        }

        private static Uri RequireHttpUri(string value, string label)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || !IsHttpUri(uri))
                throw new InvalidDataException(label + " precisa usar HTTP ou HTTPS.");
            if (!String.IsNullOrEmpty(uri.UserInfo)) throw new InvalidDataException(label + " não deve incluir usuário ou senha embutidos na URL.");
            return uri;
        }

        private static string ValidateHttpAddress(string value, string label)
        {
            RequireHttpUri(value, label);
            return value.Trim();
        }

        private static bool IsHttpUri(Uri uri)
        {
            return uri != null && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static MemoryStream ReadLimited(Stream input, int maxBytes)
        {            MemoryStream output = new MemoryStream();
            try
            {
                byte[] block = new byte[65536];
                int read;
                while ((read = input.Read(block, 0, block.Length)) > 0)
                {
                    if (output.Length + read > maxBytes) throw new InvalidDataException("A resposta excedeu o limite local de 100 MB.");
                    output.Write(block, 0, read);
                }
                output.Position = 0;
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        private static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 100 };
        }

        private static IEnumerable<object> Rows(object value)
        {
            if (value is object[]) return (object[])value;
            if (value is ArrayList) return ((ArrayList)value).Cast<object>();
            if (value is IEnumerable && !(value is string)) return ((IEnumerable)value).Cast<object>();
            return Enumerable.Empty<object>();
        }

        private static IDictionary<string, object> AsDictionary(object value)
        {
            return value as IDictionary<string, object> ?? new Dictionary<string, object>();
        }

        private static object Get(IDictionary<string, object> value, string key)
        {
            object result;
            return value != null && value.TryGetValue(key, out result) ? result : null;
        }

        private static string Value(object value, string fallback)
        {
            string text = value == null ? "" : Convert.ToString(value);
            return String.IsNullOrWhiteSpace(text) ? fallback : text;
        }

        private static string Hash(string text)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
    }

    internal sealed class CatalogRefreshResult
    {
        public List<CatalogItem> Items { get; set; }
        public List<string> Categories { get; set; }
        public string SelectedCategory { get; set; }
    }

    internal sealed class SmartGuideRefreshResult
    {
        public List<KeyValuePair<string, int>> Categories { get; set; }
        public List<CatalogItem> Items { get; set; }
        public string SelectedCategory { get; set; }
    }

    internal static class CatalogView
    {
        // Older imports and third-party playlists may persist localized or differently-cased type names.
        // Normalize only for display/filtering; never rewrite the user's stored catalog.
        private static string CanonicalType(string type)
        {
            string value = (type ?? "").Trim().ToLowerInvariant();
            if (value == "movie" || value == "movies" || value == "filme" || value == "filmes" ||
                value == "vod" || value == "video" || value == "vídeo") return "Movie";
            if (value == "series" || value == "série" || value == "séries" || value == "serie" ||
                value == "seriado" || value == "seriados" || value == "tv series" || value == "show" || value == "shows") return "Series";
            if (value == "episode" || value == "episódio" || value == "episódios" || value == "episodio" ||
                value == "episodios" || value == "season") return "Episode";
            if (value == "live" || value == "tv" || value == "canais" || value == "canal" ||
                value == "ao vivo" || value == "ao-vivo") return "Live";
            return type ?? "";
        }

        private static bool IsInSection(CatalogItem item, string section)
        {
            string type = CanonicalType(item.Type);
            string normalizedSection = CanonicalType(section);
            return section == "All" || type == normalizedSection ||
                (normalizedSection == "Series" && type == "Episode" && String.IsNullOrEmpty(item.ParentId));
        }

        public static List<CatalogItem> Filter(IList<CatalogItem> items, string section, string category, string query, CancellationToken cancellationToken, string focusedSeriesSourceId = null, string focusedSeriesId = null)
        {
            List<CatalogItem> result = new List<CatalogItem>();
            string normalizedCategory = category ?? "";
            string normalizedQuery = (query ?? "").Trim();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (CatalogItem item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item == null) continue;
                string type = CanonicalType(item.Type);
                string itemCategory = item.Category ?? "";
                string name = item.Name ?? "";
                bool inSection = IsInSection(item, section);
                if (!String.IsNullOrEmpty(focusedSeriesId))
                    inSection = type == "Episode" && String.Equals(item.SourceId, focusedSeriesSourceId, StringComparison.Ordinal) &&
                        String.Equals(item.ParentId, focusedSeriesId, StringComparison.Ordinal);
                if (!inSection) continue;
                if (normalizedCategory.Length > 0 && !String.Equals(itemCategory, normalizedCategory, StringComparison.OrdinalIgnoreCase)) continue;
                if (normalizedQuery.Length > 0 &&
                    name.IndexOf(normalizedQuery, StringComparison.OrdinalIgnoreCase) < 0 &&
                    itemCategory.IndexOf(normalizedQuery, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(item);
            }
            return result;
        }

        public static string ResolveCategory(IList<string> categories, string selected)
        {
            if (String.IsNullOrWhiteSpace(selected)) return "";
            if (categories == null) return "";
            string match = categories.FirstOrDefault(category =>
                String.Equals(category, selected, StringComparison.OrdinalIgnoreCase));
            return match ?? "";
        }

        public static List<string> Categories(IList<CatalogItem> items, string section, CancellationToken cancellationToken, string focusedSeriesSourceId = null, string focusedSeriesId = null)
        {
            HashSet<string> unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogItem item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item == null) continue;
                string type = CanonicalType(item.Type);
                string category = item.Category ?? "";
                bool inSection = IsInSection(item, section);
                if (!String.IsNullOrEmpty(focusedSeriesId))
                    inSection = type == "Episode" && String.Equals(item.SourceId, focusedSeriesSourceId, StringComparison.Ordinal) &&
                        String.Equals(item.ParentId, focusedSeriesId, StringComparison.Ordinal);
                if (inSection && !String.IsNullOrWhiteSpace(category)) unique.Add(category);
            }
            return unique.OrderBy(category => category, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    internal static class VlcRuntimeLocator
    {
        public static string FindDirectory()
        {
            List<string> candidates = new List<string>();
            Add(candidates, Environment.GetEnvironmentVariable("XENATV_VLC_DIR"));
            Add(candidates, Environment.GetEnvironmentVariable("VLC_HOME"));
            Add(candidates, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VLC"));
            Add(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC"));

            ReadRegistryInstallPath(candidates, RegistryHive.LocalMachine);
            ReadRegistryInstallPath(candidates, RegistryHive.CurrentUser);

            foreach (string candidate in candidates)
            {
                string library = Path.Combine(candidate, "libvlc.dll");
                string core = Path.Combine(candidate, "libvlccore.dll");
                string plugins = Path.Combine(candidate, "plugins");
                if (File.Exists(library) && File.Exists(core) && Directory.Exists(plugins))
                    return candidate;
            }
            return null;
        }

        private static void ReadRegistryInstallPath(List<string> candidates, RegistryHive hive)
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\VideoLAN\VLC"))
                {
                    if (key != null) Add(candidates, Convert.ToString(key.GetValue("InstallDir", "")));
                }
            }
            catch { }
        }

        private static void Add(List<string> candidates, string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return;
            try
            {
                string path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim().Trim('"')));
                if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase)) candidates.Add(path);
            }
            catch { }
        }
    }


    internal static class ChannelGuideRules
    {
        private const int MaxRecent = 40;

        public static string Key(CatalogItem item)
        {
            if (item == null) return "";
            return (item.SourceId ?? "") + "|" + (item.Id ?? "") + "|" + (item.Url ?? "");
        }

        public static bool IsFavorite(AppState state, CatalogItem item)
        {
            return state != null && state.FavoriteItemKeys != null &&
                state.FavoriteItemKeys.Contains(Key(item));
        }

        public static void ToggleFavorite(AppState state, CatalogItem item)
        {
            if (state == null || item == null) return;
            if (state.FavoriteItemKeys == null) state.FavoriteItemKeys = new List<string>();
            string key = Key(item);
            if (state.FavoriteItemKeys.Contains(key)) state.FavoriteItemKeys.Remove(key);
            else state.FavoriteItemKeys.Add(key);
        }

        public static void RememberRecent(AppState state, CatalogItem item)
        {
            if (state == null || item == null) return;
            if (state.RecentItemKeys == null) state.RecentItemKeys = new List<string>();
            string key = Key(item);
            state.RecentItemKeys.Remove(key);
            state.RecentItemKeys.Insert(0, key);
            if (state.RecentItemKeys.Count > MaxRecent)
                state.RecentItemKeys.RemoveRange(MaxRecent, state.RecentItemKeys.Count - MaxRecent);
        }

        public static List<KeyValuePair<string, int>> CategoryCounts(IList<CatalogItem> channels, AppState state)
        {
            return CategoryCounts(channels, state, CancellationToken.None);
        }

        public static List<KeyValuePair<string, int>> CategoryCounts(IList<CatalogItem> channels, AppState state, CancellationToken cancellationToken)
        {
            int total = channels == null ? 0 : channels.Count;
            int recent = 0, favorites = 0;
            HashSet<string> recentKeys = new HashSet<string>(
                state == null || state.RecentItemKeys == null ? Enumerable.Empty<string>() : state.RecentItemKeys,
                StringComparer.Ordinal);
            HashSet<string> favoriteKeys = new HashSet<string>(
                state == null || state.FavoriteItemKeys == null ? Enumerable.Empty<string>() : state.FavoriteItemKeys,
                StringComparer.Ordinal);
            Dictionary<string, int> groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (channels != null)
            {
                int index = 0;
                foreach (CatalogItem item in channels)
                {
                    if ((index++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (item == null) continue;
                    string key = Key(item);
                    if (recentKeys.Contains(key)) recent++;
                    if (favoriteKeys.Contains(key)) favorites++;
                    string group = String.IsNullOrWhiteSpace(item.Category) ? "Outros" : item.Category.Trim();
                    int count;
                    groups.TryGetValue(group, out count);
                    groups[group] = count + 1;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            List<KeyValuePair<string, int>> result = new List<KeyValuePair<string, int>>();
            result.Add(new KeyValuePair<string, int>("Todos", total));
            result.Add(new KeyValuePair<string, int>("Recentes", recent));
            result.Add(new KeyValuePair<string, int>("Favoritos", favorites));
            foreach (KeyValuePair<string, int> group in groups.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(group);
            }
            return result;
        }

        public static List<CatalogItem> Filter(IList<CatalogItem> channels, AppState state, string category, string query)
        {
            return Filter(channels, state, category, query, CancellationToken.None);
        }

        public static List<CatalogItem> Filter(IList<CatalogItem> channels, AppState state, string category, string query, CancellationToken cancellationToken)
        {
            List<CatalogItem> result = new List<CatalogItem>();
            string selected = String.IsNullOrWhiteSpace(category) ? "Todos" : category.Trim();
            string term = (query ?? "").Trim();
            if (channels == null) return result;
            HashSet<string> recentKeys = new HashSet<string>(
                state == null || state.RecentItemKeys == null ? Enumerable.Empty<string>() : state.RecentItemKeys,
                StringComparer.Ordinal);
            HashSet<string> favoriteKeys = new HashSet<string>(
                state == null || state.FavoriteItemKeys == null ? Enumerable.Empty<string>() : state.FavoriteItemKeys,
                StringComparer.Ordinal);

            int scannedCount = 0;
            foreach (CatalogItem item in channels)
            {
                if ((scannedCount++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (item == null) continue;
                string key = Key(item);
                if (String.Equals(selected, "Recentes", StringComparison.OrdinalIgnoreCase))
                {
                    if (!recentKeys.Contains(key)) continue;
                }
                else if (String.Equals(selected, "Favoritos", StringComparison.OrdinalIgnoreCase))
                {
                    if (!favoriteKeys.Contains(key)) continue;
                }
                else if (!String.Equals(selected, "Todos", StringComparison.OrdinalIgnoreCase))
                {
                    string group = String.IsNullOrWhiteSpace(item.Category) ? "Outros" : item.Category.Trim();
                    if (!String.Equals(group, selected, StringComparison.OrdinalIgnoreCase)) continue;
                }

                if (term.Length > 0 &&
                    (String.IsNullOrEmpty(item.Name) || item.Name.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) &&
                    (String.IsNullOrEmpty(item.Category) || item.Category.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;
                result.Add(item);
            }

            if (String.Equals(selected, "Recentes", StringComparison.OrdinalIgnoreCase) && state != null && state.RecentItemKeys != null)
            {
                Dictionary<string, int> order = state.RecentItemKeys.Select((key, index) => new { key, index })
                    .ToDictionary(entry => entry.key, entry => entry.index, StringComparer.Ordinal);
                result = result.OrderBy(item => order.ContainsKey(Key(item)) ? order[Key(item)] : Int32.MaxValue).ToList();
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    internal sealed class LibVlcTrackOption
    {
        public int Id { get; set; }
        public string Name { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTrackDescription
    {
        public int Id;
        public IntPtr Name;
        public IntPtr Next;
    }

    internal static class LibVlcPlayer
    {
        private static IntPtr _instance;
        private static IntPtr _player;
        private static IntPtr _media;
        private static string _vlcDirectory;
        private static IntPtr _vlcModule;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr module);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_new(int argc, IntPtr argv);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_media_player_new(IntPtr instance);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_set_hwnd(IntPtr player, IntPtr hwnd);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_set_media(IntPtr player, IntPtr media);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_media_player_play(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_set_pause(IntPtr player, int doPause);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_stop(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_media_player_get_state(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long libvlc_media_player_get_time(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long libvlc_media_player_get_length(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_set_time(IntPtr player, long time, int fast);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_audio_get_volume(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_audio_set_volume(IntPtr player, int volume);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_audio_get_track(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_audio_set_track(IntPtr player, int trackId);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_audio_get_track_description(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_video_get_spu(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_video_set_spu(IntPtr player, int spu);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_video_get_spu_description(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_track_description_list_release(IntPtr tracks);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_errmsg();
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_media_new_location(IntPtr instance, IntPtr mrl);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr libvlc_media_new_path(IntPtr instance, IntPtr path);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_add_option(IntPtr media, IntPtr option);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_release(IntPtr media);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_release(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_release(IntPtr instance);

        public static bool Available { get { return _player != IntPtr.Zero; } }

        public static void SetVideoOutput(IntPtr hwnd)
        {
            if (_player != IntPtr.Zero && hwnd != IntPtr.Zero) libvlc_media_player_set_hwnd(_player, hwnd);
        }

        public static void Initialize(IntPtr hwnd)
        {
            if (_player != IntPtr.Zero) { libvlc_media_player_set_hwnd(_player, hwnd); return; }
            _vlcDirectory = VlcRuntimeLocator.FindDirectory();
            if (String.IsNullOrWhiteSpace(_vlcDirectory))
                throw new FileNotFoundException(
                    "Não encontrei uma instalação completa do VLC 64 bits. Instale o VLC x64 ou defina VLC_HOME/XENATV_VLC_DIR para a pasta que contém libvlc.dll, libvlccore.dll e plugins.");
            string library = Path.Combine(_vlcDirectory, "libvlc.dll");
            try
            {
                if (!SetDllDirectory(_vlcDirectory))
                    throw new InvalidOperationException("O Windows não configurou a pasta de bibliotecas do VLC. Código: " + Marshal.GetLastWin32Error());
                Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", Path.Combine(_vlcDirectory, "plugins"));
                _vlcModule = LoadLibrary(library);
                if (_vlcModule == IntPtr.Zero)
                    throw new InvalidOperationException("Não foi possível carregar o runtime LibVLC instalado. Código: " + Marshal.GetLastWin32Error());
                _instance = libvlc_new(0, IntPtr.Zero);
                if (_instance == IntPtr.Zero) throw new InvalidOperationException("LibVLC não inicializou.");
                _player = libvlc_media_player_new(_instance);
                if (_player == IntPtr.Zero) throw new InvalidOperationException("LibVLC não criou o player.");
                libvlc_media_player_set_hwnd(_player, hwnd);
            }
            catch
            {
                ReleaseAfterInitializationFailure();
                throw;
            }
        }

        private static void ReleaseAfterInitializationFailure()
        {
            try { if (_media != IntPtr.Zero) { libvlc_media_release(_media); _media = IntPtr.Zero; } } catch { }
            try { if (_player != IntPtr.Zero) { libvlc_media_player_release(_player); _player = IntPtr.Zero; } } catch { }
            try { if (_instance != IntPtr.Zero) { libvlc_release(_instance); _instance = IntPtr.Zero; } } catch { }
            try { if (_vlcModule != IntPtr.Zero) { FreeLibrary(_vlcModule); _vlcModule = IntPtr.Zero; } } catch { }
            try { SetDllDirectory(null); } catch { }
            _vlcDirectory = null;
        }

        public static void Play(CatalogItem item, IntPtr hwnd)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (String.IsNullOrWhiteSpace(item.Url)) throw new InvalidDataException("O item selecionado não possui um endereço de mídia válido.");
            Initialize(hwnd);
            Stop();
            Uri fileUri;
            bool isFile = !Uri.TryCreate(item.Url, UriKind.Absolute, out fileUri) || fileUri.IsFile;
            IntPtr source = Utf8(isFile
                ? (fileUri != null && fileUri.IsFile ? fileUri.LocalPath : item.Url)
                : item.Url);
            try { _media = isFile ? libvlc_media_new_path(_instance, source) : libvlc_media_new_location(_instance, source); }
            finally { Marshal.FreeHGlobal(source); }
            if (_media == IntPtr.Zero)
            {
                string mediaError = LastError();
                throw new InvalidOperationException("LibVLC não abriu a fonte selecionada." +
                    (String.IsNullOrWhiteSpace(mediaError) ? "" : " " + mediaError));
            }
            if (!String.IsNullOrWhiteSpace(item.UserAgent))
                AddOption(":http-user-agent=" + item.UserAgent);
            if (!String.IsNullOrWhiteSpace(item.Referer))
                AddOption(":http-referrer=" + item.Referer);
            AddOption(":network-caching=1500");
            libvlc_media_player_set_media(_player, _media);
            if (libvlc_media_player_play(_player) != 0)
            {
                string playError = LastError();
                Stop();
                throw new InvalidOperationException("LibVLC recusou iniciar a mídia." +
                    (String.IsNullOrWhiteSpace(playError) ? "" : " " + playError));
            }
        }

        private static void AddOption(string value)
        {
            IntPtr text = Utf8(value);
            try { libvlc_media_add_option(_media, text); }
            finally { Marshal.FreeHGlobal(text); }
        }

        internal static int PauseCommandForState(int state)
        {
            // LibVLC: 3 = Playing, 4 = Paused. Other states are not actionable.
            if (state == 3) return 1;
            if (state == 4) return 0;
            return -1;
        }

        public static void Pause()
        {
            if (_player == IntPtr.Zero) return;
            int command = PauseCommandForState(libvlc_media_player_get_state(_player));
            if (command >= 0) libvlc_media_player_set_pause(_player, command);
        }

        public static void Stop()
        {
            if (_player != IntPtr.Zero) libvlc_media_player_stop(_player);
            if (_media != IntPtr.Zero) { libvlc_media_release(_media); _media = IntPtr.Zero; }
        }

        public static int State()
        {
            return _player == IntPtr.Zero ? 0 : libvlc_media_player_get_state(_player);
        }

        public static long TimeMs()
        {
            return _player == IntPtr.Zero ? -1 : libvlc_media_player_get_time(_player);
        }

        public static long LengthMs()
        {
            return _player == IntPtr.Zero ? -1 : libvlc_media_player_get_length(_player);
        }

        public static void SetTimeMs(long positionMs)
        {
            if (_player != IntPtr.Zero && positionMs >= 0) libvlc_media_player_set_time(_player, positionMs, 0);
        }

        public static int Volume()
        {
            return _player == IntPtr.Zero ? -1 : libvlc_audio_get_volume(_player);
        }

        public static void SetVolume(int volume)
        {
            if (_player != IntPtr.Zero)
                libvlc_audio_set_volume(_player, Math.Max(0, Math.Min(100, volume)));
        }

        private static string ReadUtf8(IntPtr value)
        {
            if (value == IntPtr.Zero) return "";
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < 4096; i++)
            {
                byte current = Marshal.ReadByte(value, i);
                if (current == 0) break;
                bytes.Add(current);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        private static List<LibVlcTrackOption> ReadTrackDescriptions(IntPtr first)
        {
            List<LibVlcTrackOption> result = new List<LibVlcTrackOption>();
            try
            {
                IntPtr current = first;
                int guard = 0;
                while (current != IntPtr.Zero && guard++ < 128)
                {
                    NativeTrackDescription native = (NativeTrackDescription)Marshal.PtrToStructure(
                        current, typeof(NativeTrackDescription));
                    string name = ReadUtf8(native.Name);
                    result.Add(new LibVlcTrackOption {
                        Id = native.Id,
                        Name = String.IsNullOrWhiteSpace(name) ? ("Faixa " + (result.Count + 1)) : name
                    });
                    current = native.Next;
                }
            }
            finally
            {
                if (first != IntPtr.Zero) libvlc_track_description_list_release(first);
            }
            return result;
        }

        public static List<LibVlcTrackOption> AudioTracks()
        {
            return _player == IntPtr.Zero
                ? new List<LibVlcTrackOption>()
                : ReadTrackDescriptions(libvlc_audio_get_track_description(_player));
        }

        public static int CurrentAudioTrack()
        {
            return _player == IntPtr.Zero ? -1 : libvlc_audio_get_track(_player);
        }

        public static bool SetAudioTrack(int trackId)
        {
            return _player != IntPtr.Zero && libvlc_audio_set_track(_player, trackId) == 0;
        }

        public static List<LibVlcTrackOption> SubtitleTracks()
        {
            return _player == IntPtr.Zero
                ? new List<LibVlcTrackOption>()
                : ReadTrackDescriptions(libvlc_video_get_spu_description(_player));
        }

        public static int CurrentSubtitleTrack()
        {
            return _player == IntPtr.Zero ? -1 : libvlc_video_get_spu(_player);
        }

        public static bool SetSubtitleTrack(int trackId)
        {
            return _player != IntPtr.Zero && libvlc_video_set_spu(_player, trackId) == 0;
        }

        public static string LastError()
        {
            IntPtr message = libvlc_errmsg();
            if (message == IntPtr.Zero) return "";
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < 2048; i++)
            {
                byte value = Marshal.ReadByte(message, i);
                if (value == 0) break;
                bytes.Add(value);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        public static void Dispose()
        {
            Stop();
            if (_player != IntPtr.Zero) { libvlc_media_player_release(_player); _player = IntPtr.Zero; }
            if (_instance != IntPtr.Zero) { libvlc_release(_instance); _instance = IntPtr.Zero; }
        }

        private static IntPtr Utf8(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes((text ?? "") + "\0");
            IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            return pointer;
        }
    }

    internal sealed class CatalogCardGrid : ScrollableControl
    {
        private readonly int CardWidth;
        private readonly int CardHeight;
        private readonly int PosterHeight;
        private readonly int Gap;
        private IList<CatalogItem> _items = new List<CatalogItem>();
        private readonly Dictionary<string, Image> _artwork = new Dictionary<string, Image>(StringComparer.Ordinal);
        private readonly Queue<string> _artworkOrder = new Queue<string>();
        private const int MaxArtworkEntries = 48;
        private readonly HashSet<string> _artworkPending = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _artworkFailedUntil = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly object _artworkGate = new object();
        private volatile bool _artworkDisposed;
        private readonly SemaphoreSlim _artworkSlots = new SemaphoreSlim(2, 2);
        private int _selectedIndex = -1;
        private int _hoverIndex = -1;
        private int _hoverPreviousIndex = -1;
        private float _hoverProgress;
        private readonly System.Windows.Forms.Timer _hoverTimer = new System.Windows.Forms.Timer();
        public event Action<CatalogItem> ItemActivated;
        public event Action<CatalogItem, string> ItemReclassifyRequested;

        public IList<CatalogItem> Items
        {
            get { return _items; }
            set {
                _items = value ?? new List<CatalogItem>();
                _selectedIndex = -1; _hoverIndex = -1; _hoverPreviousIndex = -1; _hoverProgress = 0F;
                _hoverTimer.Stop();
                UpdateScrollExtent(); Invalidate();
            }
        }

        public CatalogCardGrid() : this(236, 358, 258, 18) { }

        public CatalogCardGrid(int cardWidth, int cardHeight, int posterHeight, int gap)
        {
            CardWidth = Math.Max(145, cardWidth);
            CardHeight = Math.Max(220, cardHeight);
            PosterHeight = Math.Max(130, Math.Min(posterHeight, CardHeight - 85));
            Gap = Math.Max(8, gap);
            AutoScroll = true;
            BackColor = Color.FromArgb(12, 10, 18);
            Padding = new Padding(14, 14, 14, 18);
            TabStop = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            _hoverTimer.Interval = 16;
            _hoverTimer.Tick += delegate
            {
                _hoverProgress = Math.Min(1F, _hoverProgress + 0.16F);
                if (_hoverProgress >= 1F)
                {
                    _hoverPreviousIndex = -1;
                    _hoverTimer.Stop();
                }
                Invalidate();
            };
        }

        private int ColumnCount
        {
            get { return Math.Max(1, (Math.Max(1, ClientSize.Width - Padding.Horizontal) + Gap) / (CardWidth + Gap)); }
        }

        private int RowCount { get { return (_items.Count + ColumnCount - 1) / ColumnCount; } }
        private int StepX { get { return CardWidth + Gap; } }
        private int StepY { get { return CardHeight + Gap; } }

        private void UpdateScrollExtent()
        {
            AutoScrollMinSize = new Size(0, Padding.Top + RowCount * StepY + Padding.Bottom);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateScrollExtent();
            Invalidate();
        }

        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush brush = new SolidBrush(BackColor)) e.Graphics.FillRectangle(brush, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (_items.Count == 0)
            {
                Rectangle empty = new Rectangle(Padding.Left + 20, Padding.Top + 24, Math.Max(120, ClientSize.Width - Padding.Horizontal - 40), 112);
                using (Font title = new Font("Segoe UI Semibold", 15F, FontStyle.Bold))
                    TextRenderer.DrawText(e.Graphics, "Seu catálogo aparece aqui", title, empty, Color.FromArgb(230, 222, 241), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
                empty.Y += 34;
                using (Font message = new Font("Segoe UI", 10F))
                    TextRenderer.DrawText(e.Graphics, "Adicione uma playlist M3U ou uma fonte Xtream para carregar canais, filmes e séries.", message, empty, Color.FromArgb(151, 142, 168), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }

            int columns = ColumnCount;
            int scrollTop = -AutoScrollPosition.Y;
            int firstRow = Math.Max(0, (scrollTop - Padding.Top) / StepY - 1);
            int lastRow = Math.Min(RowCount - 1, (scrollTop + ClientSize.Height - Padding.Top) / StepY + 1);
            GraphicsState state = e.Graphics.Save();
            e.Graphics.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
            for (int row = firstRow; row <= lastRow; row++)
            {
                for (int column = 0; column < columns; column++)
                {
                    int index = row * columns + column;
                    if (index >= _items.Count) break;
                    Rectangle card = new Rectangle(Padding.Left + column * StepX, Padding.Top + row * StepY, CardWidth, CardHeight);
                    float hoverAmount = index == _hoverIndex ? _hoverProgress :
                        index == _hoverPreviousIndex ? 1F - _hoverProgress : 0F;
                    DrawCard(e.Graphics, card, _items[index], index == _selectedIndex, hoverAmount);
                }
            }
            e.Graphics.Restore(state);
        }

        private void DrawCard(Graphics graphics, Rectangle bounds, CatalogItem item, bool selected, float hoverAmount)
        {
            bool hovered = hoverAmount > 0.01F;
            Rectangle poster = new Rectangle(bounds.X + 1, bounds.Y + 1, bounds.Width - 2, Math.Min(PosterHeight, bounds.Height - 86));
            Rectangle information = new Rectangle(bounds.X + 1, poster.Bottom + 5, bounds.Width - 2, Math.Max(1, bounds.Bottom - poster.Bottom - 6));
            Color accent = TypeColor(item.Type);
            Color hoverBorder = BlendColor(Color.FromArgb(50, 44, 61), Color.FromArgb(93, 80, 116), hoverAmount);
            using (GraphicsPath path = Rounded(bounds, 13))
            using (LinearGradientBrush cardFill = new LinearGradientBrush(bounds, Color.FromArgb(30, 26, 39), Color.FromArgb(18, 16, 25), 90F))
            using (Pen border = new Pen(selected ? Color.FromArgb(172, 112, 239) : hoverBorder, selected ? 2F : 1F + hoverAmount * 0.65F))
            {
                graphics.FillPath(cardFill, path);
                graphics.DrawPath(border, path);
            }

            Image artwork = GetArtwork(item);
            using (GraphicsPath artPath = Rounded(poster, 12))
            {
                GraphicsState artState = graphics.Save();
                graphics.SetClip(artPath);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                if (artwork != null)
                {
                    Rectangle destination = poster;
                    if (item.Type == "Live")
                    {
                        using (LinearGradientBrush background = new LinearGradientBrush(poster, Color.FromArgb(37, 32, 48), Color.FromArgb(12, 15, 23), 90F))
                            graphics.FillRectangle(background, poster);
                        float scale = Math.Min((float)(poster.Width - 26) / artwork.Width, (float)(poster.Height - 42) / artwork.Height);
                        int w = Math.Max(1, (int)(artwork.Width * scale));
                        int h = Math.Max(1, (int)(artwork.Height * scale));
                        destination = new Rectangle(poster.X + (poster.Width - w) / 2, poster.Y + (poster.Height - h) / 2, w, h);
                    }
                    else
                    {
                        float scale = Math.Max((float)poster.Width / artwork.Width, (float)poster.Height / artwork.Height);
                        int w = Math.Max(1, (int)(artwork.Width * scale));
                        int h = Math.Max(1, (int)(artwork.Height * scale));
                        destination = new Rectangle(poster.X + (poster.Width - w) / 2, poster.Y + (poster.Height - h) / 2, w, h);
                    }
                    graphics.DrawImage(artwork, destination);
                    using (LinearGradientBrush shade = new LinearGradientBrush(poster, Color.FromArgb(75, 4, 5, 10), Color.FromArgb(8, 4, 5, 10), 90F))
                        graphics.FillRectangle(shade, poster);
                }
                else
                {
                    using (LinearGradientBrush art = new LinearGradientBrush(poster, Color.FromArgb(64, accent), Color.FromArgb(13, 16, 27), 135F))
                    using (Pen glow = new Pen(Color.FromArgb(90, accent), 2F))
                    using (SolidBrush text = new SolidBrush(Color.FromArgb(220, 255, 255, 255)))
                    using (SolidBrush orb = new SolidBrush(Color.FromArgb(42, accent)))
                    using (Font monogramFont = new Font("Segoe UI Light", 43F, FontStyle.Regular))
                    {
                        graphics.FillRectangle(art, poster);
                        graphics.DrawEllipse(glow, poster.Right - 78, poster.Y + 21, 48, 48);
                        graphics.DrawEllipse(glow, poster.Right - 63, poster.Y + 32, 50, 50);
                        graphics.FillEllipse(orb, poster.X + 15, poster.Y + 28, 72, 72);
                        string monogram = String.IsNullOrWhiteSpace(item.Name) ? "X" : item.Name.Trim().Substring(0, 1).ToUpperInvariant();
                        graphics.DrawString(monogram, monogramFont, text, poster.X + 25, poster.Y + 38);
                    }
                }
                graphics.Restore(artState);
            }

            Rectangle badge = new Rectangle(poster.X + 10, poster.Y + 10, 74, 22);
            using (GraphicsPath badgePath = Rounded(badge, 7))
            using (SolidBrush badgeFill = new SolidBrush(Color.FromArgb(178, 8, 8, 13)))
            using (Font badgeFont = new Font("Segoe UI", 7.2F, FontStyle.Bold))
            {
                graphics.FillPath(badgeFill, badgePath);
                TextRenderer.DrawText(graphics, TypeLabel(item.Type), badgeFont, badge, Color.FromArgb(228, 220, 242), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            string platform = PlatformLabel(item);
            if (!String.IsNullOrEmpty(platform))
            {
                Rectangle platformBadge = new Rectangle(poster.X + 10, poster.Y + 38, 116, 21);
                using (GraphicsPath platformPath = Rounded(platformBadge, 7))
                using (SolidBrush platformFill = new SolidBrush(Color.FromArgb(205, PlatformColor(platform).R, PlatformColor(platform).G, PlatformColor(platform).B)))
                using (Font platformFont = new Font("Segoe UI Semibold", 7.1F, FontStyle.Bold))
                {
                    graphics.FillPath(platformFill, platformPath);
                    TextRenderer.DrawText(graphics, platform, platformFont, platformBadge,
                        Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            }

            if (selected || hovered)
            {
                Rectangle accentLine = new Rectangle(bounds.X + 13, bounds.Bottom - 3, bounds.Width - 26, 2);
                Color accentColor = selected ? Color.FromArgb(190, 139, 255) : BlendColor(Color.FromArgb(35, 48, 47), Color.FromArgb(85, 190, 154), hoverAmount);
                using (SolidBrush accentBrush = new SolidBrush(accentColor))
                    graphics.FillRectangle(accentBrush, accentLine);
            }

            Rectangle title = new Rectangle(bounds.X + 12, information.Y + 9, bounds.Width - 24, 43);
            Rectangle category = new Rectangle(bounds.X + 12, information.Bottom - 24, bounds.Width - 24, 16);
            using (Font titleFont = new Font("Segoe UI Semibold", 9.6F, FontStyle.Bold))
                TextRenderer.DrawText(graphics, item.Name ?? "Sem título", titleFont, title, Color.FromArgb(239, 234, 247), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            using (Font categoryFont = new Font("Segoe UI", 8F))
                TextRenderer.DrawText(graphics, String.IsNullOrWhiteSpace(item.Category) ? "Sem categoria" : item.Category, categoryFont, category, Color.FromArgb(154, 145, 171), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private Image GetArtwork(CatalogItem item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Logo)) return null;
            string url = item.Logo.Trim();
            Image image;
            lock (_artworkGate)
            {
                if (_artworkDisposed) return null;
                if (_artwork.TryGetValue(url, out image)) return image;
                DateTime retryAfter;
                if (_artworkFailedUntil.TryGetValue(url, out retryAfter))
                {
                    if (DateTime.UtcNow < retryAfter) return null;
                    _artworkFailedUntil.Remove(url);
                }
                if (_artworkPending.Add(url)) LoadArtworkAsync(url);
            }
            return null;
        }

        private void DisposeArtworkSafely(Image image)
        {
            if (image == null) return;
            // Cache eviction may run on a worker while WinForms is painting this image.
            // Dispose on the UI thread so an in-progress DrawImage cannot race disposal.
            if (IsDisposed || !IsHandleCreated) { image.Dispose(); return; }
            try
            {
                if (InvokeRequired) BeginInvoke((Action)image.Dispose);
                else image.Dispose();
            }
            catch { image.Dispose(); }
        }

        private void LoadArtworkAsync(string url)
        {
            Task.Run(() =>
            {
                Image loaded = null;
                bool slotAcquired = false;
                try
                {
                    slotAcquired = _artworkSlots.Wait(6000);
                    if (!slotAcquired || IsDisposed) return;
                    Uri uri;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
                    request.Method = "GET";
                    request.Timeout = 4500;
                    request.ReadWriteTimeout = 4500;
                    request.AllowAutoRedirect = true;
                    request.UserAgent = "XenaTV-Windows/0.1";
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK ||
                            (response.ContentLength > 4 * 1024 * 1024) ||
                            String.IsNullOrEmpty(response.ContentType) ||
                            !response.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return;
                        using (Stream input = response.GetResponseStream())
                        using (MemoryStream output = new MemoryStream())
                        {
                            byte[] buffer = new byte[8192];
                            int total = 0;
                            int read;
                            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                total += read;
                                if (total > 4 * 1024 * 1024) return;
                                output.Write(buffer, 0, read);
                            }
                            output.Position = 0;
                            using (Image decoded = Image.FromStream(output))
                            {
                                if (decoded.Width <= 0 || decoded.Height <= 0 ||
                                    decoded.Width > 5000 || decoded.Height > 5000 ||
                                    (long)decoded.Width * decoded.Height > 8000000L) return;
                                double scale = Math.Min(1.0, Math.Min(420.0 / decoded.Width, 560.0 / decoded.Height));
                                int width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
                                int height = Math.Max(1, (int)Math.Round(decoded.Height * scale));
                                Bitmap thumbnail = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                                using (Graphics canvas = Graphics.FromImage(thumbnail))
                                {
                                    canvas.CompositingMode = CompositingMode.SourceCopy;
                                    canvas.CompositingQuality = CompositingQuality.HighSpeed;
                                    canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    canvas.SmoothingMode = SmoothingMode.None;
                                    canvas.DrawImage(decoded, new Rectangle(0, 0, width, height));
                                }
                                loaded = thumbnail;
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    lock (_artworkGate)
                    {
                        _artworkPending.Remove(url);
                        if (loaded != null && !_artworkDisposed && !IsDisposed)
                        {
                            _artworkFailedUntil.Remove(url);
                            Image replaced;
                            if (_artwork.TryGetValue(url, out replaced))
                            {
                                _artwork[url] = loaded;
                                if (!Object.ReferenceEquals(replaced, loaded)) DisposeArtworkSafely(replaced);
                            }
                            else
                            {
                                while (_artwork.Count >= MaxArtworkEntries && _artworkOrder.Count > 0)
                                {
                                    string oldest = _artworkOrder.Dequeue();
                                    Image evicted;
                                    if (_artwork.TryGetValue(oldest, out evicted))
                                    {
                                        _artwork.Remove(oldest);
                                        DisposeArtworkSafely(evicted);
                                    }
                                }
                                _artwork[url] = loaded;
                                _artworkOrder.Enqueue(url);
                            }
                        }
                        else if (loaded != null) loaded.Dispose();
                        else if (!IsDisposed)
                        {
                            if (_artworkFailedUntil.Count >= 128)
                                _artworkFailedUntil.Remove(_artworkFailedUntil.Keys.First());
                            _artworkFailedUntil[url] = DateTime.UtcNow.AddMinutes(5);
                        }
                    }
                    if (slotAcquired) _artworkSlots.Release();
                    if (!_artworkDisposed && !IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke((Action)delegate { if (!_artworkDisposed && !IsDisposed) Invalidate(); }); }
                        catch { }
                    }
                }
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hoverTimer.Stop();
                _hoverTimer.Dispose();
                lock (_artworkGate)
                {
                    _artworkDisposed = true;
                    foreach (Image image in _artwork.Values) image.Dispose();
                    _artwork.Clear();
                    _artworkOrder.Clear();
                    _artworkPending.Clear();
                    _artworkFailedUntil.Clear();
                }
            }
            base.Dispose(disposing);
        }

        private static GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int diameter = radius * 2;
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static string PlatformLabel(CatalogItem item)
        {
            string value = ((item == null ? "" : item.Name) + " " + (item == null ? "" : item.Category)).ToUpperInvariant();
            if (value.Contains("NETFLIX")) return "N  NETFLIX";
            if (value.Contains("PRIME VIDEO") || value.Contains("AMAZON PRIME")) return "PRIME VIDEO";
            if (value.Contains("DISNEY")) return "DISNEY+";
            if (value.Contains("PARAMOUNT")) return "PARAMOUNT+";
            if (value.Contains("GLOBOPLAY")) return "GLOBOPLAY";
            if (value.Contains("CRUNCHYROLL")) return "CRUNCHYROLL";
            if (value.Contains("APPLE TV")) return "APPLE TV+";
            if (value.Contains("HBO MAX") || value.Contains("MAX")) return "MAX";
            return "";
        }

        private static Color PlatformColor(string label)
        {
            if (label.Contains("NETFLIX")) return Color.FromArgb(190, 26, 42);
            if (label.Contains("PRIME")) return Color.FromArgb(18, 89, 138);
            if (label.Contains("DISNEY")) return Color.FromArgb(28, 67, 142);
            if (label.Contains("PARAMOUNT")) return Color.FromArgb(36, 95, 165);
            if (label.Contains("GLOBOPLAY")) return Color.FromArgb(175, 37, 48);
            if (label.Contains("CRUNCHYROLL")) return Color.FromArgb(196, 99, 22);
            if (label.Contains("APPLE")) return Color.FromArgb(77, 75, 88);
            return Color.FromArgb(58, 69, 112);
        }

        private static Color TypeColor(string type)
        {
            if (type == "Movie") return Color.FromArgb(126, 74, 211);
            if (type == "Series" || type == "Episode") return Color.FromArgb(52, 174, 138);
            if (type == "Live") return Color.FromArgb(87, 123, 224);
            return Color.FromArgb(133, 112, 155);
        }

        private static string TypeLabel(string type)
        {
            if (type == "Movie") return "FILME";
            if (type == "Series") return "SÉRIE";
            if (type == "Episode") return "EPISÓDIO";
            if (type == "Live") return "AO VIVO";
            return "REVISAR";
        }

        private int HitTest(Point point)
        {
            int x = point.X - AutoScrollPosition.X - Padding.Left;
            int y = point.Y - AutoScrollPosition.Y - Padding.Top;
            if (x < 0 || y < 0) return -1;
            int column = x / StepX;
            int row = y / StepY;
            if (column >= ColumnCount || x % StepX >= CardWidth || y % StepY >= CardHeight) return -1;
            int index = row * ColumnCount + column;
            return index < _items.Count ? index : -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            Focus();
            int index = HitTest(e.Location);
            if (index < 0) return;
            _selectedIndex = index;
            Invalidate();
            if (e.Button == MouseButtons.Right) ShowReclassificationMenu(index, e.Location);
        }

        private void ShowReclassificationMenu(int index, Point location)
        {
            if (index < 0 || index >= _items.Count) return;
            CatalogItem item = _items[index];
            if (item.Type == "Series") return; // Series containers are navigation folders, not media to reclassify.
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem classify = new ToolStripMenuItem("Classificar como");
            AddTypeChoice(classify, item, "Live", "TV ao vivo");
            AddTypeChoice(classify, item, "Movie", "Filme");
            AddTypeChoice(classify, item, "Episode", "Episódio / série");
            menu.Items.Add(classify);
            menu.Closed += delegate { menu.Dispose(); };
            menu.Show(this, location);
        }

        private void AddTypeChoice(ToolStripMenuItem parent, CatalogItem item, string type, string caption)
        {
            ToolStripMenuItem choice = new ToolStripMenuItem(caption) { Checked = String.Equals(item.Type, type, StringComparison.Ordinal), Enabled = !String.Equals(item.Type, type, StringComparison.Ordinal) };
            choice.Click += delegate {
                Action<CatalogItem, string> handler = ItemReclassifyRequested;
                if (handler != null) handler(item, type);
            };
            parent.DropDownItems.Add(choice);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left) Activate(HitTest(e.Location));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = HitTest(e.Location);
            if (next == _hoverIndex) return;
            _hoverPreviousIndex = _hoverIndex;
            _hoverIndex = next;
            _hoverProgress = 0F;
            _hoverTimer.Start();
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex >= 0)
            {
                _hoverPreviousIndex = _hoverIndex;
                _hoverIndex = -1;
                _hoverProgress = 0F;
                _hoverTimer.Start();
                Invalidate();
            }
        }

        private static Color BlendColor(Color from, Color to, float amount)
        {
            float t = Math.Max(0F, Math.Min(1F, amount));
            return Color.FromArgb(
                (int)(from.A + (to.A - from.A) * t),
                (int)(from.R + (to.R - from.R) * t),
                (int)(from.G + (to.G - from.G) * t),
                (int)(from.B + (to.B - from.B) * t));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int next = _selectedIndex < 0 ? 0 : _selectedIndex;
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { Activate(next); e.Handled = true; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Left) next--;
            else if (e.KeyCode == Keys.Right) next++;
            else if (e.KeyCode == Keys.Up) next -= ColumnCount;
            else if (e.KeyCode == Keys.Down) next += ColumnCount;
            else { base.OnKeyDown(e); return; }
            if (_items.Count > 0) _selectedIndex = Math.Max(0, Math.Min(_items.Count - 1, next));
            EnsureSelectedVisible();
            Invalidate();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        private void EnsureSelectedVisible()
        {
            if (_selectedIndex < 0) return;
            int top = Padding.Top + (_selectedIndex / ColumnCount) * StepY;
            int scrollTop = -AutoScrollPosition.Y;
            int target = scrollTop;
            if (top < scrollTop) target = top;
            else if (top + CardHeight > scrollTop + ClientSize.Height) target = top + CardHeight - ClientSize.Height;
            if (target != scrollTop) AutoScrollPosition = new Point(0, Math.Max(0, target));
        }

        private void Activate(int index)
        {
            if (index < 0 || index >= _items.Count) return;
            _selectedIndex = index;
            Invalidate();
            Action<CatalogItem> handler = ItemActivated;
            if (handler != null) handler(_items[index]);
        }
    }

    internal sealed class MainForm : Form
    {
        private AppState _state;
        private readonly CatalogCardGrid _grid = new CatalogCardGrid();
        private readonly TextBox _search = new TextBox();
        private readonly ComboBox _category = new ComboBox();
        private readonly Label _sectionTitle = new Label();
        private readonly Label _heroTitle = new Label();
        private readonly Label _heroSubtitle = new Label();
        private readonly Label _status = new Label();
        private readonly Label _playerStatus = new Label();
        private readonly Panel _video = new Panel();
        private TableLayoutPanel _playerLayout;
        private TableLayoutPanel _contentLayout;
        private TableLayoutPanel _rootLayout;
        private Panel _heroPanel;
        private TableLayoutPanel _homeHost;
        private Panel _homeHeroPanel;
        private readonly Timer _homeHeroTransitionTimer = new Timer();
        private float _homeHeroFadeProgress = 1F;
        private string _homeHeroFeaturedKey;
        private Label _homeHeroTitle;
        private Label _homeHeroSubtitle;
        private FlowLayoutPanel _homeEpisodeList;
        private FlowLayoutPanel _homeResumeList;
        private CatalogCardGrid _homeRecommendations = new CatalogCardGrid(170, 320, 215, 14);
        private CatalogItem _homeFeaturedItem;
        private Image _homeBannerImage;
        private Panel _guideHost;
        private Panel _guideOverlayPanel;
        private Button _guideExitButton;
        private bool _liveImmersiveMode;
        private FormBorderStyle _savedFormBorderStyle;
        private FormWindowState _savedWindowState;
        private Rectangle _savedWindowBounds;
        private FlowLayoutPanel _guideCategoryList;
        private readonly ToolTip _guideToolTips = new ToolTip();
        private ListView _guideChannels;
        private Label _guidePreviewTitle;
        private Label _guideEpgStatus;
        private Button _guideFavoriteButton;
        private Button _guideLoadMoreButton;
        private ImageList _guideImages;
        private readonly HashSet<string> _guideLogoPending = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _guideLogoLoaded = new HashSet<string>(StringComparer.Ordinal);
        private readonly LinkedList<string> _guideLogoOrder = new LinkedList<string>();
        private readonly Dictionary<string, LinkedListNode<string>> _guideLogoOrderNodes = new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
        private const int MaxGuideLogoEntries = 256;
        private readonly SemaphoreSlim _guideLogoSlots = new SemaphoreSlim(2, 2);
        private readonly Timer _epgUiTimer = new Timer();
        private CancellationTokenSource _epgLoadCancellation;
        private Dictionary<string, List<EpgProgram>> _epgByChannel = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
        private bool _epgLoading;
        private string _guideActiveCategory = "Todos";
        private CatalogItem _guideSelectedItem;
        private List<CatalogItem> _guideFilteredItems = new List<CatalogItem>();
        private int _guideShown = 160;
        private int _guideRefreshVersion;
        private CancellationTokenSource _guideFilterCancellation;
        private bool _guideUpdatingList;
        private Button _playPauseButton;
        private Button _fullScreenButton;
        private Button _audioTrackButton;
        private Button _subtitleTrackButton;
        private readonly TrackBar _seekBar = new TrackBar();
        private readonly Label _elapsedTime = new Label();
        private readonly Label _durationTime = new Label();
        private readonly TrackBar _volumeBar = new TrackBar();
        private bool _seekDragging;
        private Form _fullScreenForm;
        private Panel _fullScreenVideo;
        private TrackBar _fullScreenSeekBar;
        private TrackBar _fullScreenVolumeBar;
        private Button _fullScreenPauseButton;
        private Label _fullScreenTimeLabel;
        private bool _fullScreenSeekDragging;
        private readonly Timer _fullScreenUiTimer = new Timer();
        private readonly Timer _filterTimer = new Timer();
        private readonly Timer _playerTimer = new Timer();
        private readonly List<Button> _importButtons = new List<Button>();
        private Button _cancelImportButton;
        private CancellationTokenSource _importCancellation;
        private CancellationTokenSource _episodeCancellation;
        private bool _reclassifying;
        private bool _loadingEpisodes;
        private bool _stateLoading = true;
        private bool _stateLoadFailed;
        private bool _closing;
        private readonly Dictionary<string, Button> _sectionButtons = new Dictionary<string, Button>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _navigationProgress = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _navigationTargets = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Timer _navigationTimer = new Timer();
        private List<CatalogItem> _visible = new List<CatalogItem>();
        private CancellationTokenSource _catalogFilterCancellation;
        private int _catalogRefreshVersion;
        private bool _categoriesNeedRefresh = true;
        private bool _playerErrorReported;
        private CatalogItem _playingItem;
        private readonly Dictionary<string, PlaybackProgressEntry> _playbackProgress = PlaybackProgressStore.Load();
        private string _pendingResumeRestoreKey;
        private int _resumeRestoreAttempts;
        private string _resumeRestoreFailedKey;
        private string _lastProgressSavedKey;
        private long _lastProgressSaveUtcTicks;
        private long _lastResumeUiRefreshUtcTicks;
        private string _focusedSeriesSourceId;
        private string _focusedSeriesId;
        private string _section = "Home";
        private bool _updatingCategories;

        public MainForm()
        {
            Text = "XenaTV · Windows 0.1";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1000, 700);
            Size = new Size(1440, 900);
            WindowState = FormWindowState.Maximized;
            BackColor = Color.FromArgb(9, 8, 18);
            ForeColor = Color.FromArgb(245, 241, 250);
            Font = new Font("Segoe UI", 10F);
            KeyPreview = true;
            _state = new AppState();
            _navigationTimer.Interval = 16;
            _navigationTimer.Tick += AnimateNavigationSelection;
            _homeHeroTransitionTimer.Interval = 16;
            _homeHeroTransitionTimer.Tick += delegate {
                _homeHeroFadeProgress = Math.Min(1F, _homeHeroFadeProgress + 0.12F);
                if (_homeHeroPanel != null && !_homeHeroPanel.IsDisposed) _homeHeroPanel.Invalidate();
                if (_homeHeroFadeProgress >= 1F) _homeHeroTransitionTimer.Stop();
            };
            _fullScreenUiTimer.Interval = 400;
            _fullScreenUiTimer.Tick += UpdateFullScreenControls;
            BuildLayout();
            SetImportControls(false);
            _status.Text = "Carregando catálogo local em segundo plano…";
            _filterTimer.Interval = 250;
            _filterTimer.Tick += delegate { _filterTimer.Stop(); RefreshCatalogAsync(); };
            _playerTimer.Interval = 500;
            _playerTimer.Tick += delegate { UpdatePlayerState(); };
            _playerTimer.Start();
            _epgUiTimer.Interval = 60000;
            _epgUiTimer.Tick += delegate { if (_section == "Live") UpdateGuidePreview(); };
            _epgUiTimer.Start();
            ApplySectionLayout();
        }

        private void BuildLayout()
        {
            _rootLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = BackColor };
            TableLayoutPanel root = _rootLayout;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);

            Panel header = new Panel { Dock = DockStyle.Fill, Padding = new Padding(22, 9, 22, 8) };
            header.Paint += delegate(object sender, PaintEventArgs e) {
                using (LinearGradientBrush brush = new LinearGradientBrush(header.ClientRectangle,
                    Color.FromArgb(42, 27, 70), Color.FromArgb(14, 28, 30), 0F))
                    e.Graphics.FillRectangle(brush, header.ClientRectangle);
                using (Pen pen = new Pen(Color.FromArgb(72, 75, 70, 104))) e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
            };
            PictureBox brandMark = new PictureBox {
                Location = new Point(22, 12), Size = new Size(48, 48),
                SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent, TabStop = false
            };
            try { brandMark.Image = Image.FromFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "xenatv-mark.png")); }
            catch { brandMark.Visible = false; }
            Label brand = new Label { Text = "XenaTV", AutoSize = true, Font = new Font("Segoe UI Semibold", 27F, FontStyle.Bold), ForeColor = Color.FromArgb(229, 211, 255), Location = new Point(82, 5) };
            Label subtitle = new Label { Text = "SUA CENTRAL DE ENTRETENIMENTO", AutoSize = true, Font = new Font("Segoe UI", 8F, FontStyle.Bold), ForeColor = Color.FromArgb(143, 207, 180), Location = new Point(218, 31) };
            header.Controls.Add(brandMark); header.Controls.Add(brand); header.Controls.Add(subtitle);
            root.Controls.Add(header, 0, 0);

            TableLayoutPanel body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = BackColor };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 224));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(body, 0, 1);

            Panel sidebar = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(15, 13, 23), Padding = new Padding(14, 22, 12, 12) };
            FlowLayoutPanel nav = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, Height = 380 };
            AddNav(nav, "⌂   INÍCIO", "Home");
            AddNav(nav, "◉   TV AO VIVO", "Live");
            AddNav(nav, "▣   FILMES", "Movie");
            AddNav(nav, "▤   SÉRIES", "Series");
            AddNav(nav, "⌕   TODOS OS ITENS", "All");
            Button sources = StyledButton("⚙   FONTES E LISTAS", false);
            sources.Width = 198; sources.Click += delegate { ShowSources(); };
            nav.Controls.Add(sources);
            sidebar.Controls.Add(nav);
            Label sidebarNote = new Label { Dock = DockStyle.Bottom, Height = 58, Text = "Importações protegidas na conta atual do Windows.", ForeColor = Color.FromArgb(143, 135, 159), Font = new Font("Segoe UI", 8.5F) };
            sidebar.Controls.Add(sidebarNote);
            body.Controls.Add(sidebar, 0, 0);

            TableLayoutPanel content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(22, 12, 22, 12) };
            _contentLayout = content;
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 140));
            // Give the video a real viewing area; the catalog remains scrollable above it.
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            body.Controls.Add(content, 1, 0);

            FlowLayoutPanel toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 5, 0, 4) };
            _sectionTitle.Text = "INÍCIO"; _sectionTitle.Width = 160; _sectionTitle.Height = 38; _sectionTitle.TextAlign = ContentAlignment.MiddleLeft;
            _sectionTitle.Font = new Font("Segoe UI Semibold", 16F, FontStyle.Bold); _sectionTitle.ForeColor = Color.FromArgb(235, 229, 245);
            _search.Width = 230; _search.Height = 36; _search.Font = Font; _search.BackColor = Color.FromArgb(22, 19, 31); _search.ForeColor = ForeColor; _search.BorderStyle = BorderStyle.FixedSingle; _search.PlaceholderTextCompat("Pesquisar catálogo...");
            _search.TextChanged += delegate { _filterTimer.Stop(); _filterTimer.Start(); };
            _category.Width = 150; _category.DropDownStyle = ComboBoxStyle.DropDownList; _category.BackColor = Color.FromArgb(22, 19, 31); _category.ForeColor = ForeColor; _category.Items.Add("Todas as categorias"); _category.SelectedIndex = 0; _category.SelectedIndexChanged += delegate { if (!_updatingCategories) RefreshCatalogAsync(); };
            Button addFile = StyledButton("+ M3U ARQUIVO", false); addFile.Width = 125; addFile.Click += async delegate { await AddM3uFileAsync(); }; _importButtons.Add(addFile);
            Button addUrl = StyledButton("+ M3U URL", false); addUrl.Width = 105; addUrl.Click += async delegate { await AddM3uUrlAsync(); }; _importButtons.Add(addUrl);
            Button addXtream = StyledButton("+ XTREAM", true); addXtream.Width = 105; addXtream.Click += async delegate { await AddXtreamAsync(); }; _importButtons.Add(addXtream);
            _cancelImportButton = StyledButton("CANCELAR", false); _cancelImportButton.Width = 95; _cancelImportButton.Enabled = false;
            _cancelImportButton.Click += delegate { if (_importCancellation != null) _importCancellation.Cancel(); };
            toolbar.Controls.Add(_sectionTitle); toolbar.Controls.Add(_search); toolbar.Controls.Add(_category); toolbar.Controls.Add(addFile); toolbar.Controls.Add(addUrl); toolbar.Controls.Add(addXtream); toolbar.Controls.Add(_cancelImportButton);
            content.Controls.Add(toolbar, 0, 0);

            Panel hero = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(20, 16, 31), Margin = new Padding(0, 0, 0, 7), Padding = new Padding(18, 10, 18, 10) };
            _heroPanel = hero;
            hero.Paint += delegate(object sender, PaintEventArgs e) {
                using (LinearGradientBrush brush = new LinearGradientBrush(hero.ClientRectangle, Color.FromArgb(43, 28, 68), Color.FromArgb(12, 34, 38), 0F))
                    e.Graphics.FillRectangle(brush, hero.ClientRectangle);
                using (Pen line = new Pen(Color.FromArgb(75, 146, 112, 188))) e.Graphics.DrawRectangle(line, 0, 0, hero.Width - 1, hero.Height - 1);
            };
            Label eyebrow = new Label { Text = "XENATV  /  ENTRETENIMENTO PARA VOCÊ", AutoSize = true, ForeColor = Color.FromArgb(135, 211, 181), Font = new Font("Segoe UI", 7.8F, FontStyle.Bold), Location = new Point(18, 13) };
            _heroTitle.AutoSize = false; _heroTitle.Location = new Point(18, 34); _heroTitle.Size = new Size(520, 34); _heroTitle.Font = new Font("Segoe UI Semibold", 17F, FontStyle.Bold); _heroTitle.ForeColor = Color.FromArgb(244, 238, 252); _heroTitle.Text = "Sua próxima história começa aqui";
            _heroSubtitle.AutoSize = false; _heroSubtitle.Location = new Point(20, 71); _heroSubtitle.Size = new Size(520, 30); _heroSubtitle.Font = new Font("Segoe UI", 9.5F); _heroSubtitle.ForeColor = Color.FromArgb(185, 174, 204); _heroSubtitle.Text = "Importe uma fonte para carregar seu catálogo.";
            hero.Controls.Add(eyebrow); hero.Controls.Add(_heroTitle); hero.Controls.Add(_heroSubtitle);
            PictureBox banner = new PictureBox { Dock = DockStyle.Right, Width = 405, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent, TabStop = false };
            try { banner.Image = Image.FromFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "xenatv-cosmic-banner.jpg")); }
            catch { banner.Visible = false; }
            hero.SizeChanged += delegate {
                if (!banner.Visible) return;
                banner.Width = Math.Min(405, Math.Max(240, hero.ClientSize.Width * 36 / 100));
                int textWidth = Math.Max(170, hero.ClientSize.Width - banner.Width - 48);
                _heroTitle.Width = textWidth;
                _heroSubtitle.Width = textWidth;
            };
            hero.Controls.Add(banner);
            content.Controls.Add(hero, 0, 1);

            _grid.Dock = DockStyle.Fill;
            _grid.ItemActivated += async delegate(CatalogItem item) { await PlayOrOpenSeriesAsync(item); };
            _grid.ItemReclassifyRequested += async delegate(CatalogItem item, string type) { await ReclassifyItemAsync(item, type); };
            content.Controls.Add(_grid, 0, 2);

            TableLayoutPanel player = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.FromArgb(5, 5, 8), Margin = new Padding(0, 9, 0, 0), Padding = new Padding(1) };
            _playerLayout = player;
            player.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            player.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            player.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            player.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            _video.Dock = DockStyle.Fill; _video.BackColor = Color.Black; _video.Margin = Padding.Empty;
            _video.DoubleClick += delegate {
                if (_liveImmersiveMode) ToggleGuideOverlay();
                else if (_fullScreenForm != null) CloseFullScreen(true);
            };
            player.Controls.Add(_video, 0, 0);

            TableLayoutPanel seekPanel = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
                BackColor = Color.FromArgb(13, 11, 19), Padding = new Padding(8, 0, 8, 0), Margin = Padding.Empty
            };
            seekPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
            seekPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            seekPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
            _elapsedTime.Text = "0:00";
            _elapsedTime.Dock = DockStyle.Fill; _elapsedTime.TextAlign = ContentAlignment.MiddleCenter;
            _elapsedTime.ForeColor = Color.FromArgb(184, 174, 201); _elapsedTime.Font = new Font("Segoe UI", 7.5F);
            _durationTime.Text = "--:--";
            _durationTime.Dock = DockStyle.Fill; _durationTime.TextAlign = ContentAlignment.MiddleCenter;
            _durationTime.ForeColor = Color.FromArgb(184, 174, 201); _durationTime.Font = new Font("Segoe UI", 7.5F);
            _seekBar.Dock = DockStyle.Fill; _seekBar.Minimum = 0; _seekBar.Maximum = 1000;
            _seekBar.SmallChange = 1; _seekBar.LargeChange = 25; _seekBar.TickStyle = TickStyle.None;
            _seekBar.AutoSize = false; _seekBar.Height = 25; _seekBar.Enabled = false;
            _seekBar.BackColor = Color.FromArgb(13, 11, 19);
            _seekBar.MouseDown += delegate { _seekDragging = true; };
            _seekBar.MouseUp += delegate { _seekDragging = false; SeekToSliderPosition(); };
            _seekBar.KeyUp += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right || e.KeyCode == Keys.Home || e.KeyCode == Keys.End)
                    SeekToSliderPosition();
            };
            _seekBar.ValueChanged += delegate {
                if (_seekDragging && _playingItem != null) {
                    long length = LibVlcPlayer.LengthMs();
                    if (length > 0) _elapsedTime.Text = FormatProgressTime(SeekTimeForValue(_seekBar.Value, length));
                }
            };
            seekPanel.Controls.Add(_elapsedTime, 0, 0);
            seekPanel.Controls.Add(_seekBar, 1, 0);
            seekPanel.Controls.Add(_durationTime, 2, 0);
            player.Controls.Add(seekPanel, 0, 1);

            FlowLayoutPanel controls = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 16, 25), Padding = new Padding(8, 6, 8, 5), WrapContents = false };
            _playPauseButton = StyledButton("▶ / ⏸", false);
            _playPauseButton.Width = 112;
            _playPauseButton.Click += delegate { LibVlcPlayer.Pause(); };
            Button stop = StyledButton("PARAR", false); stop.Width = 82; stop.Click += delegate {
                UpdatePlaybackProgress();
                PersistPlaybackProgress(true);
                LibVlcPlayer.Stop();
                _playingItem = null;
                _pendingResumeRestoreKey = null;
                _resumeRestoreFailedKey = null;
                RefreshHomeDashboard();
                _playerErrorReported = false;
                _playerStatus.Text = "Reprodução parada";
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(183, 174, 198);
            };
            _playerStatus.AutoSize = false; _playerStatus.Width = 450; _playerStatus.Height = 31; _playerStatus.TextAlign = ContentAlignment.MiddleLeft; _playerStatus.ForeColor = Color.FromArgb(183, 174, 198);
            controls.SizeChanged += delegate { _playerStatus.Width = Math.Max(90, controls.ClientSize.Width - 685); };
            _fullScreenButton = StyledButton("TELA CHEIA", false); _fullScreenButton.Width = 112;
            _fullScreenButton.Click += delegate { ToggleFullScreen(); };
            _audioTrackButton = StyledButton("ÁUDIO", false); _audioTrackButton.Width = 72;
            _audioTrackButton.Click += delegate { ShowAudioTracks(_audioTrackButton); };
            _subtitleTrackButton = StyledButton("LEGENDAS", false); _subtitleTrackButton.Width = 88;
            _subtitleTrackButton.Click += delegate { ShowSubtitleTracks(_subtitleTrackButton); };
            Label volumeLabel = new Label {
                Text = "VOL", Width = 34, Height = 30, TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(184, 174, 201), Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                Margin = new Padding(3, 5, 0, 0)
            };
            _volumeBar.Minimum = 0; _volumeBar.Maximum = 100; _volumeBar.Value = 80;
            _volumeBar.SmallChange = 1; _volumeBar.LargeChange = 5; _volumeBar.TickStyle = TickStyle.None;
            _volumeBar.Width = 96; _volumeBar.Height = 30; _volumeBar.AutoSize = false; _volumeBar.Enabled = false;
            _volumeBar.BackColor = Color.FromArgb(18, 16, 25); _volumeBar.Margin = new Padding(0, 2, 4, 0);
            _volumeBar.Scroll += delegate { LibVlcPlayer.SetVolume(_volumeBar.Value); };
            controls.SizeChanged += delegate { _playerStatus.Width = Math.Max(90, controls.ClientSize.Width - 685); };
            controls.Controls.Add(_playPauseButton); controls.Controls.Add(stop);
            controls.Controls.Add(_audioTrackButton); controls.Controls.Add(_subtitleTrackButton);
            controls.Controls.Add(_fullScreenButton);
            controls.Controls.Add(volumeLabel); controls.Controls.Add(_volumeBar); controls.Controls.Add(_playerStatus);
            player.Controls.Add(controls, 0, 2);
            _status.Dock = DockStyle.Fill; _status.ForeColor = Color.FromArgb(151, 143, 167);
            player.Controls.Add(_status, 0, 3);
            content.Controls.Add(player, 0, 3);
            _guideHost = BuildSmartGuide();
            content.Controls.Add(_guideHost, 0, 2);
            content.SetRowSpan(_guideHost, 2);
            _guideHost.Visible = false;

            _homeHost = BuildHomeDashboard();
            content.Controls.Add(_homeHost, 0, 1);
            content.SetRowSpan(_homeHost, 3);
            _homeHost.Visible = false;
            Load += delegate {
                try {
                    LibVlcPlayer.Initialize(_video.Handle);
                    int currentVolume = LibVlcPlayer.Volume();
                    if (currentVolume >= 0)
                    {
                        _volumeBar.Value = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, currentVolume));
                        _volumeBar.Enabled = true;
                    }
                    _playerStatus.Text = "LibVLC nativo disponível";
                }
                catch (Exception ex)
                {
                    AppDiagnostics.Write("player-initialize", ex);
                    _playerStatus.ForeColor = Color.FromArgb(224, 137, 137);
                    _playerStatus.Text = "Player indisponível: " + AppDiagnostics.SafeSummary(ex);
                }
            };
            Shown += async delegate { await LoadStateAsync(); };
            FormClosing += delegate {
                CloseFullScreen(false);
                _closing = true;
                _filterTimer.Stop(); _playerTimer.Stop(); _epgUiTimer.Stop(); _navigationTimer.Stop(); _homeHeroTransitionTimer.Stop(); _fullScreenUiTimer.Stop();
                if (_epgLoadCancellation != null) { _epgLoadCancellation.Cancel(); _epgLoadCancellation = null; }
                if (_guideFilterCancellation != null) { _guideFilterCancellation.Cancel(); _guideFilterCancellation = null; }
                PersistPlaybackProgress(true);
                _catalogRefreshVersion++;
                CancelCatalogFilter();
                if (_importCancellation != null) _importCancellation.Cancel();
                CancelEpisodeLoad();
                _guideToolTips.Dispose();
                if (_guideImages != null) _guideImages.Dispose();
                _guideLogoPending.Clear();
                _guideLogoLoaded.Clear();
                _guideLogoOrder.Clear();
                _guideLogoOrderNodes.Clear();
                if (_homeBannerImage != null) _homeBannerImage.Dispose();
                LibVlcPlayer.Dispose();
            };
        }

        private void ToggleFullScreen()
        {
            if (_liveImmersiveMode) { ToggleGuideOverlay(); return; }
            if (_fullScreenForm != null && !_fullScreenForm.IsDisposed) { CloseFullScreen(true); return; }
            if (!LibVlcPlayer.Available) { _playerStatus.Text = "Inicie uma reprodução antes de abrir a tela cheia."; return; }
            if (_playerLayout == null || _video.IsDisposed) return;

            Form screen = new Form {
                Text = "XenaTV · Reprodução",
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                Bounds = Screen.FromControl(this).Bounds,
                BackColor = Color.Black,
                KeyPreview = true,
                ShowInTaskbar = false,
                TopMost = true
            };

            _fullScreenForm = screen;
            _fullScreenVideo = _video;

            // Keep the exact same WinForms video surface/ HWND that LibVLC is already
            // rendering into. Rebinding libvlc_media_player_set_hwnd while playback is
            // active can leave the renderer attached to the old target (black screen).
            screen.FormClosing += delegate { RestoreVideoSurface(screen); _fullScreenUiTimer.Stop(); };
            screen.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.F11)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    CloseFullScreen(true);
                }
                else if (e.KeyCode == Keys.Space)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    LibVlcPlayer.Pause();
                }
                else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    SeekBySeconds(e.KeyCode == Keys.Left ? -10 : 10);
                }
            };
            screen.FormClosed += delegate {
                if (Object.ReferenceEquals(_fullScreenForm, screen))
                {
                    _fullScreenForm = null;
                    _fullScreenVideo = null;
                }
                if (_fullScreenButton != null && !_fullScreenButton.IsDisposed)
                    _fullScreenButton.Text = "TELA CHEIA";
                _fullScreenSeekBar = null;
                _fullScreenVolumeBar = null;
                _fullScreenPauseButton = null;
                _fullScreenTimeLabel = null;
                _fullScreenSeekDragging = false;
            };

            try
            {
                _playerLayout.Controls.Remove(_video);
                screen.Controls.Add(_video);
                _video.Dock = DockStyle.Fill;
                _video.Margin = Padding.Empty;
                Panel controlsOverlay = BuildFullScreenControls(screen);
                screen.Controls.Add(controlsOverlay);
                controlsOverlay.BringToFront();
                screen.Show(this);
                screen.Activate();
                screen.Focus();
                _fullScreenUiTimer.Start();
                UpdateFullScreenControls(null, EventArgs.Empty);
                _fullScreenButton.Text = "SAIR TELA CHEIA";
            }
            catch
            {
                RestoreVideoSurface(screen);
                _fullScreenForm = null;
                _fullScreenVideo = null;
                try { if (!screen.IsDisposed) screen.Close(); } catch { }
                throw;
            }
        }

        private Panel BuildFullScreenControls(Form screen)
        {
            Panel overlay = new Panel {
                Dock = DockStyle.Bottom, Height = 68,
                BackColor = Color.FromArgb(238, 12, 10, 20),
                Padding = new Padding(12, 8, 12, 7), Margin = Padding.Empty
            };
            FlowLayoutPanel row = new FlowLayoutPanel {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, BackColor = Color.Transparent,
                Padding = new Padding(0), Margin = Padding.Empty
            };

            _fullScreenPauseButton = StyledButton("⏸  PAUSAR", false);
            _fullScreenPauseButton.Width = 102; _fullScreenPauseButton.Height = 42; _fullScreenPauseButton.Margin = new Padding(2, 4, 5, 2);
            _fullScreenPauseButton.Click += delegate { LibVlcPlayer.Pause(); };
            Button back = StyledButton("−10 s", false);
            back.Width = 64; back.Height = 42; back.Margin = new Padding(2, 4, 3, 2);
            back.Click += delegate { SeekBySeconds(-10); };
            Button forward = StyledButton("+10 s", false);
            forward.Width = 64; forward.Height = 42; forward.Margin = new Padding(2, 4, 5, 2);
            forward.Click += delegate { SeekBySeconds(10); };

            _fullScreenSeekBar = new TrackBar {
                Minimum = 0, Maximum = 1000, SmallChange = 1, LargeChange = 25,
                TickStyle = TickStyle.None, AutoSize = false, Height = 35,
                Width = Math.Max(180, Math.Min(520, screen.ClientSize.Width / 3)),
                BackColor = Color.FromArgb(12, 10, 20), Enabled = false,
                Margin = new Padding(2, 7, 4, 0)
            };
            _fullScreenTimeLabel = new Label {
                Text = "0:00 / --:--", Width = 112, Height = 42,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(216, 207, 232),
                Font = new Font("Segoe UI", 8F),
                Margin = new Padding(0, 4, 4, 0)
            };
            _fullScreenSeekBar.MouseDown += delegate { _fullScreenSeekDragging = true; };
            _fullScreenSeekBar.MouseUp += delegate {
                _fullScreenSeekDragging = false;
                long duration = LibVlcPlayer.LengthMs();
                if (duration > 0) LibVlcPlayer.SetTimeMs(SeekTimeForValue(_fullScreenSeekBar.Value, duration));
                UpdateFullScreenControls(null, EventArgs.Empty);
            };

            Label volumeLabel = new Label {
                Text = "VOL", Width = 32, Height = 42,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(184, 174, 201),
                Font = new Font("Segoe UI", 7.5F, FontStyle.Bold),
                Margin = new Padding(2, 4, 0, 0)
            };
            _fullScreenVolumeBar = new TrackBar {
                Minimum = 0, Maximum = 100, Value = Math.Max(0, Math.Min(100, LibVlcPlayer.Volume())),
                SmallChange = 1, LargeChange = 5, TickStyle = TickStyle.None,
                AutoSize = false, Height = 35, Width = 100,
                BackColor = Color.FromArgb(12, 10, 20),
                Enabled = LibVlcPlayer.Available,
                Margin = new Padding(0, 7, 5, 0)
            };
            _fullScreenVolumeBar.Scroll += delegate { LibVlcPlayer.SetVolume(_fullScreenVolumeBar.Value); };

            Button exit = StyledButton("SAIR", true);
            exit.Width = 80; exit.Height = 42; exit.Margin = new Padding(3, 4, 2, 2);
            exit.Click += delegate { CloseFullScreen(true); };

            row.Controls.Add(_fullScreenPauseButton);
            row.Controls.Add(back);
            row.Controls.Add(forward);
            Button audioTracks = StyledButton("ÁUDIO", false);
            audioTracks.Width = 70; audioTracks.Height = 42; audioTracks.Margin = new Padding(2, 4, 3, 2);
            audioTracks.Click += delegate { ShowAudioTracks(audioTracks); };
            Button subtitleTracks = StyledButton("LEG", false);
            subtitleTracks.Width = 58; subtitleTracks.Height = 42; subtitleTracks.Margin = new Padding(2, 4, 3, 2);
            subtitleTracks.Click += delegate { ShowSubtitleTracks(subtitleTracks); };
            row.Controls.Add(audioTracks);
            row.Controls.Add(subtitleTracks);
            row.Controls.Add(_fullScreenSeekBar);
            row.Controls.Add(_fullScreenTimeLabel);
            row.Controls.Add(volumeLabel);
            row.Controls.Add(_fullScreenVolumeBar);
            row.Controls.Add(exit);
            overlay.Controls.Add(row);
            return overlay;
        }

        private void UpdateFullScreenControls(object sender, EventArgs e)
        {
            if (_fullScreenForm == null || _fullScreenForm.IsDisposed ||
                _fullScreenSeekBar == null || _fullScreenSeekBar.IsDisposed) return;
            long position = LibVlcPlayer.TimeMs();
            long duration = LibVlcPlayer.LengthMs();
            bool canSeek = duration > 0 && position >= 0;
            _fullScreenSeekBar.Enabled = canSeek;
            if (canSeek)
            {
                if (!_fullScreenSeekDragging)
                    _fullScreenSeekBar.Value = TimeToSeekValue(position, duration);
                if (_fullScreenTimeLabel != null)
                    _fullScreenTimeLabel.Text = FormatProgressTime(position) + " / " + FormatProgressTime(duration);
            }
            else if (_fullScreenTimeLabel != null) _fullScreenTimeLabel.Text = "0:00 / --:--";

            int playerState = LibVlcPlayer.State();
            if (_fullScreenPauseButton != null && !_fullScreenPauseButton.IsDisposed)
                _fullScreenPauseButton.Text = playerState == 4 ? "▶  RETOMAR" : "⏸  PAUSAR";
            int volume = LibVlcPlayer.Volume();
            if (_fullScreenVolumeBar != null && !_fullScreenVolumeBar.IsDisposed &&
                !_fullScreenVolumeBar.Focused && volume >= 0 && volume <= 100)
                _fullScreenVolumeBar.Value = volume;
        }

        private void RestoreVideoSurface(Form screen)
        {
            if (_video == null || _video.IsDisposed || _playerLayout == null || _playerLayout.IsDisposed) return;
            if (Object.ReferenceEquals(_video.Parent, _playerLayout)) return;

            try
            {
                if (_video.Parent != null) _video.Parent.Controls.Remove(_video);
                _video.Dock = DockStyle.Fill;
                _video.Margin = Padding.Empty;
                _playerLayout.Controls.Add(_video, 0, 0);
                _video.BringToFront();
                _playerLayout.PerformLayout();
            }
            catch (Exception ex)
            {
                AppDiagnostics.Write("fullscreen-restore-surface", ex);
            }
        }

        private void CloseFullScreen(bool restoreFocus)
        {
            Form screen = _fullScreenForm;
            if (screen == null || screen.IsDisposed) return;

            RestoreVideoSurface(screen);
            _fullScreenForm = null;
            _fullScreenVideo = null;
            screen.Close();
            if (_fullScreenButton != null && !_fullScreenButton.IsDisposed)
                _fullScreenButton.Text = "TELA CHEIA";
            if (restoreFocus && !IsDisposed) Activate();
        }


        private TableLayoutPanel BuildHomeDashboard()
        {
            TableLayoutPanel home = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                BackColor = Color.FromArgb(9, 8, 18), Padding = new Padding(0, 0, 0, 0)
            };
            home.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31F));
            home.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 69F));

            TableLayoutPanel left = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                BackColor = Color.FromArgb(14, 12, 22), Padding = new Padding(10, 7, 12, 7)
            };
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 53F));
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 47F));
            home.Controls.Add(left, 0, 0);

            Panel episodesPanel = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 16, 28),
                Padding = new Padding(12, 9, 12, 8), Margin = new Padding(0, 0, 0, 8)
            };
            Label episodesHeading = new Label {
                Text = "NOVOS EPISÓDIOS", Dock = DockStyle.Top, Height = 32,
                ForeColor = Color.FromArgb(187, 170, 220),
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _homeEpisodeList = new FlowLayoutPanel {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, BackColor = Color.Transparent,
                Padding = new Padding(0, 4, 0, 2)
            };
            episodesPanel.Controls.Add(_homeEpisodeList);
            episodesPanel.Controls.Add(episodesHeading);
            left.Controls.Add(episodesPanel, 0, 0);

            Panel resumePanel = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 16, 28),
                Padding = new Padding(12, 9, 12, 8), Margin = new Padding(0, 5, 0, 0)
            };
            Label resumeHeading = new Label {
                Text = "CONTINUAR ASSISTINDO", Dock = DockStyle.Top, Height = 32,
                ForeColor = Color.FromArgb(187, 170, 220),
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _homeResumeList = new FlowLayoutPanel {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, BackColor = Color.Transparent, Padding = new Padding(0, 3, 0, 2)
            };
            resumePanel.Controls.Add(_homeResumeList);
            resumePanel.Controls.Add(resumeHeading);
            left.Controls.Add(resumePanel, 0, 1);

            TableLayoutPanel right = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                BackColor = Color.FromArgb(9, 8, 18), Padding = new Padding(0, 7, 5, 7)
            };
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 55F));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 45F));
            home.Controls.Add(right, 1, 0);

            Panel hero = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(17, 13, 29),
                Margin = new Padding(0, 0, 0, 9), Padding = new Padding(20, 16, 20, 14)
            };
            _homeHeroPanel = hero;
            try {
                string bannerPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "xenatv-cosmic-banner.jpg");
                if (File.Exists(bannerPath)) _homeBannerImage = Image.FromFile(bannerPath);
            } catch { _homeBannerImage = null; }
            hero.Paint += delegate(object sender, PaintEventArgs e) {
                Rectangle bounds = hero.ClientRectangle;
                if (bounds.Width <= 0 || bounds.Height <= 0) return;
                if (_homeBannerImage != null) {
                    float scale = Math.Max((float)bounds.Width / _homeBannerImage.Width, (float)bounds.Height / _homeBannerImage.Height);
                    int width = Math.Max(1, (int)Math.Ceiling(_homeBannerImage.Width * scale));
                    int height = Math.Max(1, (int)Math.Ceiling(_homeBannerImage.Height * scale));
                    Rectangle destination = new Rectangle(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
                    e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    e.Graphics.DrawImage(_homeBannerImage, destination);
                } else {
                    using (LinearGradientBrush fallback = new LinearGradientBrush(bounds, Color.FromArgb(43, 28, 68), Color.FromArgb(10, 32, 37), 35F))
                        e.Graphics.FillRectangle(fallback, bounds);
                }
                using (LinearGradientBrush shade = new LinearGradientBrush(bounds, Color.FromArgb(225, 5, 5, 14), Color.FromArgb(36, 5, 5, 14), 0F))
                    e.Graphics.FillRectangle(shade, bounds);
                DrawHomeConstellations(e.Graphics, bounds);
                int transitionShade = (int)Math.Round((1F - _homeHeroFadeProgress) * 72F);
                if (transitionShade > 0)
                {
                    using (SolidBrush fade = new SolidBrush(Color.FromArgb(transitionShade, 7, 5, 14)))
                        e.Graphics.FillRectangle(fade, bounds);
                }
                using (Pen border = new Pen(Color.FromArgb(83, 153, 109, 220), 1F))
                    e.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
            };

            Label eyebrow = new Label {
                Text = "XENATV  •  UM UNIVERSO DE HISTÓRIAS",
                AutoSize = true, Location = new Point(22, 22),
                ForeColor = Color.FromArgb(97, 255, 188),
                Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold),
                BackColor = Color.Transparent
            };
            _homeHeroTitle = new Label {
                Text = "Sua próxima história começa aqui",
                Location = new Point(22, 58), Size = new Size(620, 46),
                ForeColor = Color.FromArgb(250, 247, 255),
                Font = new Font("Segoe UI Semibold", 25F, FontStyle.Bold),
                BackColor = Color.Transparent
            };
            _homeHeroSubtitle = new Label {
                Text = "Filmes, séries e canais reunidos no seu universo XenaTV.",
                Location = new Point(24, 111), Size = new Size(620, 44),
                ForeColor = Color.FromArgb(218, 211, 233),
                Font = new Font("Segoe UI", 10F),
                BackColor = Color.Transparent
            };
            Button watch = StyledButton("▶  ASSISTIR", true);
            watch.Location = new Point(22, 169); watch.Size = new Size(142, 42);
            watch.Click += async delegate {
                if (_homeFeaturedItem != null) await PlayOrOpenSeriesAsync(_homeFeaturedItem);
                else if (_sectionButtons.ContainsKey("Movie")) _sectionButtons["Movie"].PerformClick();
            };
            Button browse = StyledButton("EXPLORAR CATÁLOGO", false);
            browse.Location = new Point(176, 169); browse.Size = new Size(172, 42);
            browse.Click += delegate {
                if (_sectionButtons.ContainsKey("Movie")) _sectionButtons["Movie"].PerformClick();
            };
            hero.Controls.Add(eyebrow);
            hero.Controls.Add(_homeHeroTitle);
            hero.Controls.Add(_homeHeroSubtitle);
            hero.Controls.Add(watch);
            hero.Controls.Add(browse);
            hero.SizeChanged += delegate {
                int textWidth = Math.Max(250, hero.ClientSize.Width - 54);
                _homeHeroTitle.Width = textWidth;
                _homeHeroSubtitle.Width = textWidth;
                int buttonY = Math.Max(157, Math.Min(190, hero.ClientSize.Height - 62));
                watch.Location = new Point(22, buttonY);
                browse.Location = new Point(176, buttonY);
            };

            Panel recommendations = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 10, 20),
                Padding = new Padding(3, 4, 3, 0), Margin = Padding.Empty
            };
            Label recommendationsHeading = new Label {
                Text = "VOCÊ PODE GOSTAR", Dock = DockStyle.Top, Height = 34,
                ForeColor = Color.FromArgb(237, 231, 247),
                Font = new Font("Segoe UI Semibold", 11F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _homeRecommendations.Dock = DockStyle.Fill;
            _homeRecommendations.BackColor = Color.FromArgb(12, 10, 20);
            _homeRecommendations.Padding = new Padding(5, 5, 5, 8);
            _homeRecommendations.ItemActivated += async delegate(CatalogItem item) { await PlayOrOpenSeriesAsync(item); };
            _homeRecommendations.ItemReclassifyRequested += async delegate(CatalogItem item, string type) { await ReclassifyItemAsync(item, type); };
            recommendations.Controls.Add(_homeRecommendations);
            recommendations.Controls.Add(recommendationsHeading);
            right.Controls.Add(hero, 0, 0);
            right.Controls.Add(recommendations, 0, 1);
            return home;
        }

        private void RefreshHomeResumeList(List<CatalogItem> media)
        {
            if (_homeResumeList == null || _homeResumeList.IsDisposed) return;
            _homeResumeList.SuspendLayout();
            _homeResumeList.Controls.Clear();
            Dictionary<string, CatalogItem> byKey = media
                .Where(item => item != null)
                .GroupBy(ChannelGuideRules.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            List<CatalogItem> resume = new List<CatalogItem>();
            foreach (string key in (_state.RecentItemKeys ?? new List<string>()))
            {
                CatalogItem item;
                PlaybackProgressEntry progress;
                if (byKey.TryGetValue(key, out item) && _playbackProgress.TryGetValue(key, out progress) &&
                    (item.Type == "Movie" || item.Type == "Episode") && progress.PositionMs > 15000 &&
                    progress.DurationMs > 0 && progress.PositionMs < progress.DurationMs - 30000)
                    resume.Add(item);
                if (resume.Count >= 5) break;
            }
            if (_playingItem != null && (_playingItem.Type == "Movie" || _playingItem.Type == "Episode"))
            {
                string activeKey = ChannelGuideRules.Key(_playingItem);
                if (!resume.Any(item => String.Equals(ChannelGuideRules.Key(item), activeKey, StringComparison.Ordinal)))
                    resume.Insert(0, _playingItem);
            }
            if (resume.Count == 0)
            {
                Label empty = new Label {
                    Text = "Seus filmes e episódios com progresso salvo aparecerão aqui.",
                    Width = Math.Max(160, _homeResumeList.ClientSize.Width - 12), Height = 48,
                    ForeColor = Color.FromArgb(154, 145, 171), Font = new Font("Segoe UI", 8.6F)
                };
                _homeResumeList.Controls.Add(empty);
            }
            else
            {
                foreach (CatalogItem item in resume.Take(5))
                {
                    string key = ChannelGuideRules.Key(item);
                    PlaybackProgressEntry progress;
                    _playbackProgress.TryGetValue(key, out progress);
                    long position = progress == null ? 0 : progress.PositionMs;
                    long duration = progress == null ? 0 : progress.DurationMs;
                    int percent = duration <= 0 ? 0 : (int)Math.Max(0, Math.Min(1000, position * 1000L / duration));
                    Panel row = new Panel {
                        Width = Math.Max(170, _homeResumeList.ClientSize.Width - 18), Height = 55,
                        BackColor = Color.FromArgb(25, 21, 36), Margin = new Padding(0, 2, 0, 3)
                    };
                    Label title = new Label {
                        Text = item.Name ?? "Título", Location = new Point(8, 4),
                        Size = new Size(Math.Max(100, row.Width - 62), 20),
                        ForeColor = Color.FromArgb(240, 235, 248),
                        Font = new Font("Segoe UI Semibold", 8.4F, FontStyle.Bold),
                        AutoEllipsis = true
                    };
                    Label detail = new Label {
                        Text = duration > 0 ? FormatProgressTime(position) + " / " + FormatProgressTime(duration) : "Reprodução atual",
                        Location = new Point(8, 25), Size = new Size(Math.Max(100, row.Width - 62), 15),
                        ForeColor = Color.FromArgb(164, 153, 184), Font = new Font("Segoe UI", 7.4F)
                    };
                    ProgressBar bar = new ProgressBar {
                        Location = new Point(8, 43), Size = new Size(Math.Max(80, row.Width - 60), 7),
                        Minimum = 0, Maximum = 1000, Value = percent, Style = ProgressBarStyle.Continuous
                    };
                    Button play = new Button {
                        Text = "▶", Location = new Point(row.Width - 43, 10), Size = new Size(34, 34),
                        FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(230, 224, 245),
                        ForeColor = Color.FromArgb(26, 18, 38), Cursor = Cursors.Hand
                    };
                    play.FlatAppearance.BorderSize = 0;
                    play.Click += async delegate { await PlayOrOpenSeriesAsync(item); };
                    row.Controls.Add(title); row.Controls.Add(detail); row.Controls.Add(bar); row.Controls.Add(play);
                    _homeResumeList.Controls.Add(row);
                }
            }
            _homeResumeList.ResumeLayout();
        }

        private static string FormatProgressTime(long milliseconds)
        {
            if (milliseconds < 0) milliseconds = 0;
            TimeSpan value = TimeSpan.FromMilliseconds(milliseconds);
            return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");
        }

        internal static int TimeToSeekValue(long positionMs, long durationMs)
        {
            if (durationMs <= 0) return 0;
            long clamped = Math.Max(0, Math.Min(durationMs, positionMs));
            return (int)Math.Max(0, Math.Min(1000, clamped * 1000L / durationMs));
        }

        internal static long SeekTimeForValue(int value, long durationMs)
        {
            if (durationMs <= 0) return 0;
            int clamped = Math.Max(0, Math.Min(1000, value));
            return durationMs * clamped / 1000L;
        }

        private void SeekToSliderPosition()
        {
            if (_playingItem == null || !LibVlcPlayer.Available) return;
            long duration = LibVlcPlayer.LengthMs();
            if (duration <= 0) return;
            LibVlcPlayer.SetTimeMs(SeekTimeForValue(_seekBar.Value, duration));
            RefreshSeekBar();
        }

        private void SeekBySeconds(int seconds)
        {
            if (_playingItem == null || !LibVlcPlayer.Available) return;
            long duration = LibVlcPlayer.LengthMs();
            long position = LibVlcPlayer.TimeMs();
            if (position < 0) return;
            long target = Math.Max(0, Math.Min(duration > 0 ? duration - 500 : Int64.MaxValue, position + seconds * 1000L));
            LibVlcPlayer.SetTimeMs(target);
        }

        private void RefreshSeekBar()
        {
            if (_seekBar == null || _seekBar.IsDisposed) return;
            long duration = LibVlcPlayer.LengthMs();
            long position = LibVlcPlayer.TimeMs();
            bool seekable = duration > 0 && position >= 0 && (_playingItem != null);
            _seekBar.Enabled = seekable;
            if (!seekable)
            {
                _elapsedTime.Text = "0:00";
                _durationTime.Text = "--:--";
                return;
            }
            if (!_seekDragging)
            {
                int value = TimeToSeekValue(position, duration);
                if (_seekBar.Value != value) _seekBar.Value = value;
            }
            _elapsedTime.Text = FormatProgressTime(position);
            _durationTime.Text = FormatProgressTime(duration);
        }

        private void DrawHomeConstellations(Graphics graphics, Rectangle bounds)
        {
            PointF[] stars = new PointF[] {
                new PointF(.08F,.22F), new PointF(.17F,.13F), new PointF(.28F,.22F),
                new PointF(.38F,.12F), new PointF(.49F,.23F), new PointF(.61F,.13F),
                new PointF(.75F,.21F), new PointF(.87F,.12F), new PointF(.94F,.29F),
                new PointF(.14F,.69F), new PointF(.25F,.58F), new PointF(.37F,.72F),
                new PointF(.53F,.58F), new PointF(.67F,.75F), new PointF(.81F,.58F),
                new PointF(.91F,.75F)
            };
            int[,] links = new int[,] {
                {0,1},{1,2},{2,3},{3,4},{4,5},{5,6},{6,7},{7,8},
                {9,10},{10,11},{11,12},{12,13},{13,14},{14,15},
                {2,10},{4,12},{6,14}
            };
            using (Pen line = new Pen(Color.FromArgb(43, 164, 112, 245), 1F))
            using (SolidBrush purpleStar = new SolidBrush(Color.FromArgb(155, 188, 139, 255)))
            using (SolidBrush greenStar = new SolidBrush(Color.FromArgb(125, 68, 255, 176)))
            {
                for (int i = 0; i < links.GetLength(0); i++) {
                    PointF a = new PointF(bounds.X + stars[links[i,0]].X * bounds.Width, bounds.Y + stars[links[i,0]].Y * bounds.Height);
                    PointF b = new PointF(bounds.X + stars[links[i,1]].X * bounds.Width, bounds.Y + stars[links[i,1]].Y * bounds.Height);
                    graphics.DrawLine(line, a, b);
                }
                for (int i = 0; i < stars.Length; i++) {
                    float x = bounds.X + stars[i].X * bounds.Width;
                    float y = bounds.Y + stars[i].Y * bounds.Height;
                    graphics.FillEllipse(i % 5 == 0 ? greenStar : purpleStar, x - 1.7F, y - 1.7F, 3.4F, 3.4F);
                }
            }
        }

        internal static CatalogItem SelectFeaturedItem(IEnumerable<CatalogItem> mediaItems, CatalogItem playingItem,
            IDictionary<string, PlaybackProgressEntry> progress)
        {
            List<CatalogItem> media = (mediaItems ?? Enumerable.Empty<CatalogItem>())
                .Where(item => item != null && (item.Type == "Movie" || item.Type == "Episode" || item.Type == "Series"))
                .ToList();
            if (playingItem != null && (playingItem.Type == "Movie" || playingItem.Type == "Episode"))
            {
                string playingKey = ChannelGuideRules.Key(playingItem);
                CatalogItem active = media.FirstOrDefault(item => ChannelGuideRules.Key(item) == playingKey);
                if (active != null) return active;
            }
            CatalogItem recentlyWatched = media
                .Where(item => item.Type == "Movie" || item.Type == "Episode")
                .OrderByDescending(item => {
                    PlaybackProgressEntry entry;
                    return progress != null && progress.TryGetValue(ChannelGuideRules.Key(item), out entry)
                        ? entry.UpdatedUtcTicks : 0L;
                })
                .FirstOrDefault();
            return recentlyWatched ?? media.FirstOrDefault(item => item.Type == "Movie")
                ?? media.FirstOrDefault(item => item.Type == "Episode")
                ?? media.FirstOrDefault();
        }

        internal static List<CatalogItem> SelectLatestEpisodes(IEnumerable<CatalogItem> mediaItems)
        {
            return (mediaItems ?? Enumerable.Empty<CatalogItem>())
                .Where(item => item != null && item.Type == "Episode")
                .OrderByDescending(item => item.Season)
                .ThenByDescending(item => item.Episode)
                .ThenBy(item => item.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();
        }

        private void RefreshHomeDashboard()
        {
            if (_homeHost == null || _state == null || _closing) return;
            List<CatalogItem> media = (_visible ?? new List<CatalogItem>())
                .Where(item => item != null && (item.Type == "Movie" || item.Type == "Episode" || item.Type == "Series"))
                .ToList();
            CatalogItem nextFeatured = SelectFeaturedItem(media, _playingItem, _playbackProgress);
            string nextFeaturedKey = nextFeatured == null ? "" : ChannelGuideRules.Key(nextFeatured);
            if (!String.Equals(_homeHeroFeaturedKey ?? "", nextFeaturedKey, StringComparison.Ordinal))
            {
                _homeHeroFeaturedKey = nextFeaturedKey;
                _homeHeroFadeProgress = 0F;
                _homeHeroTransitionTimer.Start();
            }
            _homeFeaturedItem = nextFeatured;
            _homeHeroTitle.Text = _homeFeaturedItem == null
                ? "Sua próxima história começa aqui" : _homeFeaturedItem.Name ?? "Destaque da sua biblioteca";
            _homeHeroSubtitle.Text = _homeFeaturedItem == null
                ? "Importe uma lista M3U ou uma fonte Xtream para descobrir seu catálogo."
                : DisplayType(_homeFeaturedItem.Type) + "  •  " +
                    (String.IsNullOrWhiteSpace(_homeFeaturedItem.Category) ? "Da sua biblioteca" : _homeFeaturedItem.Category) +
                    "  •  " + media.Count.ToString("N0") + " títulos disponíveis";

            _homeEpisodeList.SuspendLayout();
            _homeEpisodeList.Controls.Clear();
            List<CatalogItem> episodes = SelectLatestEpisodes(media);
            if (episodes.Count == 0) {
                Label empty = new Label {
                    Text = "Os episódios da sua lista aparecerão aqui.",
                    ForeColor = Color.FromArgb(154, 145, 171), AutoSize = false,
                    Width = Math.Max(150, _homeEpisodeList.ClientSize.Width - 8), Height = 44,
                    Font = new Font("Segoe UI", 8.8F)
                };
                _homeEpisodeList.Controls.Add(empty);
            } else {
                for (int i = 0; i < episodes.Count; i++) {
                    CatalogItem episode = episodes[i];
                    string detail = episode.Season > 0 && episode.Episode > 0
                        ? "T" + episode.Season.ToString() + "  •  EP " + episode.Episode.ToString()
                        : (String.IsNullOrWhiteSpace(episode.Category) ? "Episódio da sua lista" : episode.Category);
                    Button card = StyledButton(episode.Name + Environment.NewLine + detail, false);
                    card.Width = Math.Max(190, _homeEpisodeList.ClientSize.Width - 12);
                    card.Height = 66; card.TextAlign = ContentAlignment.MiddleLeft;
                    card.Padding = new Padding(12, 0, 8, 0);
                    card.Click += async delegate { await PlayOrOpenSeriesAsync(episode); };
                    _homeEpisodeList.Controls.Add(card);
                }
            }
            _homeEpisodeList.ResumeLayout();

            RefreshHomeResumeList(media);

            List<CatalogItem> recommendations = media
                .Where(item => _homeFeaturedItem == null || !String.Equals(ChannelGuideRules.Key(item), ChannelGuideRules.Key(_homeFeaturedItem), StringComparison.Ordinal))
                .OrderByDescending(item => {
                    PlaybackProgressEntry progress;
                    return _playbackProgress.TryGetValue(ChannelGuideRules.Key(item), out progress) ? progress.UpdatedUtcTicks : 0L;
                })
                .Take(4).ToList();
            _homeRecommendations.Items = recommendations;
            if (_homeHeroPanel != null) _homeHeroPanel.Invalidate();
        }

        private Panel BuildSmartGuide()
        {
            Panel guide = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.Black,
                Margin = Padding.Empty, Padding = Padding.Empty
            };

            // The existing LibVLC surface becomes the full-screen background.
            // The channel browser is a floating glass panel on top of the video.
            _playerLayout.Dock = DockStyle.Fill;
            _playerLayout.Margin = Padding.Empty;
            guide.Controls.Add(_playerLayout);

            Panel glass = new Panel {
                Location = new Point(22, 24),
                Size = new Size(490, 620),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left,
                Padding = new Padding(10),
                BackColor = Color.FromArgb(210, 12, 10, 21)
            };
            _guideOverlayPanel = glass;
            glass.Paint += delegate(object sender, PaintEventArgs e) {
                Rectangle bounds = glass.ClientRectangle;
                if (bounds.Width < 2 || bounds.Height < 2) return;
                using (LinearGradientBrush fill = new LinearGradientBrush(
                    bounds, Color.FromArgb(222, 10, 8, 19), Color.FromArgb(190, 28, 21, 41), 0F))
                    e.Graphics.FillRectangle(fill, bounds);
                using (Pen border = new Pen(Color.FromArgb(115, 168, 117, 220), 1F))
                    e.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
            };

            TableLayoutPanel glassLayout = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4,
                BackColor = Color.Transparent, Padding = Padding.Empty, Margin = Padding.Empty
            };
            glassLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
            glassLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            glassLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            glassLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            glassLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            glassLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));

            TableLayoutPanel heading = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 4)
            };
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            _guidePreviewTitle = new Label {
                Text = "TV AO VIVO", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(240, 233, 250),
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                AutoEllipsis = true
            };
            _guideExitButton = StyledButton("← VOLTAR", false);
            _guideExitButton.Width = 102;
            _guideExitButton.Height = 34;
            _guideExitButton.Margin = new Padding(2, 4, 2, 4);
            _guideExitButton.Click += delegate { ExitLiveGuideToHome(); };
            heading.Controls.Add(_guidePreviewTitle, 0, 0);
            heading.Controls.Add(_guideExitButton, 1, 0);
            glassLayout.Controls.Add(heading, 0, 0);
            glassLayout.SetColumnSpan(heading, 2);

            Panel categories = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(95, 17, 14, 27),
                Padding = new Padding(3, 4, 3, 4), Margin = new Padding(0, 0, 4, 0)
            };
            TableLayoutPanel categoryLayout = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                BackColor = Color.Transparent
            };
            categoryLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            categoryLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Label categoryTitle = new Label {
                Text = "GRUPOS", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(142, 211, 182),
                Font = new Font("Segoe UI Semibold", 8F, FontStyle.Bold)
            };
            _guideCategoryList = new FlowLayoutPanel {
                Dock = DockStyle.Fill, AutoScroll = true,
                FlowDirection = FlowDirection.TopDown, WrapContents = false,
                BackColor = Color.Transparent, Padding = new Padding(0, 3, 0, 3)
            };
            categoryLayout.Controls.Add(categoryTitle, 0, 0);
            categoryLayout.Controls.Add(_guideCategoryList, 0, 1);
            categories.Controls.Add(categoryLayout);
            glassLayout.Controls.Add(categories, 0, 1);

            Panel channels = new Panel {
                Dock = DockStyle.Fill, BackColor = Color.FromArgb(82, 12, 10, 21),
                Padding = new Padding(5, 4, 4, 4), Margin = Padding.Empty
            };
            TableLayoutPanel channelLayout = new TableLayoutPanel {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                BackColor = Color.Transparent
            };
            channelLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            channelLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            channelLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            Label channelTitle = new Label {
                Text = "CANAIS", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(239, 233, 247),
                Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold)
            };
            _guideImages = new ImageList { ImageSize = new Size(40, 40), ColorDepth = ColorDepth.Depth32Bit };
            _guideChannels = new ListView {
                Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                MultiSelect = false, HideSelection = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(37, 31, 48),
                ForeColor = Color.FromArgb(244, 239, 250),
                Font = new Font("Segoe UI", 9F),
                SmallImageList = _guideImages, ShowItemToolTips = true
            };
            _guideChannels.Columns.Add("CANAL", 190);
            _guideChannels.Columns.Add("GRUPO", 90);
            _guideChannels.SizeChanged += delegate {
                if (_guideChannels.Columns.Count < 2) return;
                int available = Math.Max(150, _guideChannels.ClientSize.Width - 8);
                _guideChannels.Columns[0].Width = (int)(available * 0.66F);
                _guideChannels.Columns[1].Width = available - _guideChannels.Columns[0].Width;
            };
            _guideChannels.SelectedIndexChanged += async delegate {
                if (_guideUpdatingList || _guideChannels.SelectedItems.Count == 0) return;
                CatalogItem item = _guideChannels.SelectedItems[0].Tag as CatalogItem;
                if (item == null) return;
                _guideSelectedItem = item;
                ChannelGuideRules.RememberRecent(_state, item);
                PersistGuideState();
                UpdateGuidePreview();
                RefreshSmartGuide();
                await PlayOrOpenSeriesAsync(item);
            };
            _guideChannels.DoubleClick += delegate {
                if (_liveImmersiveMode) ToggleGuideOverlay();
                else ToggleFullScreen();
            };
            _guideLoadMoreButton = StyledButton("MAIS CANAIS", false);
            _guideLoadMoreButton.Dock = DockStyle.Fill;
            _guideLoadMoreButton.Height = 34;
            _guideLoadMoreButton.Margin = new Padding(1, 3, 1, 1);
            _guideLoadMoreButton.Click += delegate { _guideShown += 120; RefreshSmartGuide(); };
            channelLayout.Controls.Add(channelTitle, 0, 0);
            channelLayout.Controls.Add(_guideChannels, 0, 1);
            channelLayout.Controls.Add(_guideLoadMoreButton, 0, 2);
            channels.Controls.Add(channelLayout);
            glassLayout.Controls.Add(channels, 1, 1);

            _guideFavoriteButton = StyledButton("☆ FAVORITAR CANAL", false);
            _guideFavoriteButton.Dock = DockStyle.Fill;
            _guideFavoriteButton.Margin = new Padding(0, 4, 0, 4);
            _guideFavoriteButton.Click += delegate {
                if (_guideSelectedItem == null) return;
                ChannelGuideRules.ToggleFavorite(_state, _guideSelectedItem);
                PersistGuideState();
                UpdateGuidePreview();
                RefreshSmartGuide();
            };
            glassLayout.Controls.Add(_guideFavoriteButton, 0, 2);
            glassLayout.SetColumnSpan(_guideFavoriteButton, 2);

            _guideEpgStatus = new Label {
                Text = "A programação depende do XMLTV configurado na fonte.",
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(190, 179, 207),
                Font = new Font("Segoe UI", 8F),
                AutoEllipsis = true
            };
            glassLayout.Controls.Add(_guideEpgStatus, 0, 3);
            glassLayout.SetColumnSpan(_guideEpgStatus, 2);

            glass.Controls.Add(glassLayout);
            guide.Controls.Add(glass);
            glass.BringToFront();
            guide.Resize += delegate {
                if (glass.IsDisposed) return;
                int width = Math.Max(420, Math.Min(540, (int)(guide.ClientSize.Width * 0.38F)));
                int height = Math.Max(360, guide.ClientSize.Height - 150);
                glass.Location = new Point(22, 24);
                glass.Size = new Size(Math.Min(width, Math.Max(320, guide.ClientSize.Width - 44)), height);
            };
            return guide;
        }

        private void ToggleGuideOverlay()
        {
            if (_guideOverlayPanel == null || _guideOverlayPanel.IsDisposed) return;
            _guideOverlayPanel.Visible = !_guideOverlayPanel.Visible;
            if (_fullScreenButton != null && !_fullScreenButton.IsDisposed)
                _fullScreenButton.Text = _guideOverlayPanel.Visible ? "OCULTAR LISTA" : "MOSTRAR LISTA";
        }

        private void ExitLiveGuideToHome()
        {
            if (!_liveImmersiveMode) return;
            _section = "Home";
            _sectionTitle.Text = "INÍCIO";
            _focusedSeriesSourceId = null;
            _focusedSeriesId = null;
            UpdateNavigationSelection();
            ApplySectionLayout();
            RefreshCatalogAsync(true);
        }

        private void SetLiveImmersiveMode(bool enabled)
        {
            if (enabled == _liveImmersiveMode || _guideHost == null) return;
            if (enabled)
            {
                _savedFormBorderStyle = FormBorderStyle;
                _savedWindowState = WindowState;
                _savedWindowBounds = Bounds;
                _liveImmersiveMode = true;
                if (_guideHost.Parent != null) _guideHost.Parent.Controls.Remove(_guideHost);
                Controls.Add(_guideHost);
                _guideHost.Dock = DockStyle.Fill;
                _guideHost.Visible = true;
                _rootLayout.Visible = false;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;
                _guideHost.BringToFront();
                if (_fullScreenButton != null && !_fullScreenButton.IsDisposed)
                    _fullScreenButton.Text = "OCULTAR LISTA";
            }
            else
            {
                _liveImmersiveMode = false;
                Controls.Remove(_guideHost);
                _contentLayout.Controls.Add(_guideHost, 0, 2);
                _contentLayout.SetRowSpan(_guideHost, 2);
                _guideHost.Visible = false;
                _rootLayout.Visible = true;
                FormBorderStyle = _savedFormBorderStyle;
                if (_savedWindowState == FormWindowState.Maximized)
                    WindowState = FormWindowState.Maximized;
                else
                {
                    WindowState = FormWindowState.Normal;
                    Bounds = _savedWindowBounds;
                    if (_savedWindowState == FormWindowState.Minimized)
                        WindowState = FormWindowState.Minimized;
                }
                if (_fullScreenButton != null && !_fullScreenButton.IsDisposed)
                    _fullScreenButton.Text = "TELA CHEIA";
            }
        }

        private void ApplySectionLayout()
        {
            bool liveGuide = String.Equals(_section, "Live", StringComparison.Ordinal);
            bool home = String.Equals(_section, "Home", StringComparison.Ordinal);
            bool catalog = !liveGuide && !home;

            if (_heroPanel != null) _heroPanel.Visible = catalog;
            if (_contentLayout != null && _contentLayout.RowStyles.Count > 1)
                _contentLayout.RowStyles[1].Height = (liveGuide || home) ? 0F : 140F;

            if (_homeHost != null) _homeHost.Visible = home;
            if (_grid != null) _grid.Visible = catalog;
            if (_category != null) _category.Visible = catalog;

            if (liveGuide && _guideHost != null)
            {
                if (!Object.ReferenceEquals(_playerLayout.Parent, _guideHost))
                    _guideHost.Controls.Add(_playerLayout);
                _playerLayout.Dock = DockStyle.Fill;
                _playerLayout.Visible = true;
            }
            else if (_contentLayout != null && _playerLayout != null)
            {
                if (!Object.ReferenceEquals(_playerLayout.Parent, _contentLayout))
                    _contentLayout.Controls.Add(_playerLayout, 0, 3);
                _contentLayout.SetRowSpan(_playerLayout, 1);
                _playerLayout.Visible = !home;
            }

            if (liveGuide)
            {
                _guideHost.Visible = true;
                SetLiveImmersiveMode(true);
                if (_guideHost != null) _guideHost.BringToFront();
            }
            else
            {
                SetLiveImmersiveMode(false);
                if (_guideHost != null) _guideHost.Visible = false;
                if (home && _homeHost != null) _homeHost.BringToFront();
                else if (catalog && _grid != null) _grid.BringToFront();
            }
        }

        private void RefreshSmartGuide()
        {
            if (_section != "Live" || _guideChannels == null || _state == null || _closing) return;

            List<CatalogItem> itemSnapshot = _state.Items.ToList();
            AppState guideState = new AppState {
                FavoriteItemKeys = (_state.FavoriteItemKeys ?? new List<string>()).ToList(),
                RecentItemKeys = (_state.RecentItemKeys ?? new List<string>()).ToList()
            };
            string selectedCategory = _guideActiveCategory;
            string query = _search.Text;
            int requestVersion = ++_guideRefreshVersion;
            CancellationTokenSource previous = _guideFilterCancellation;
            if (previous != null) previous.Cancel();
            CancellationTokenSource current = new CancellationTokenSource();
            _guideFilterCancellation = current;
            CancellationToken cancellationToken = current.Token;

            Task.Run(() => {
                cancellationToken.ThrowIfCancellationRequested();
                List<CatalogItem> liveItems = CatalogView.Filter(
                    itemSnapshot, "Live", "", "", cancellationToken);
                List<KeyValuePair<string, int>> counts = ChannelGuideRules.CategoryCounts(liveItems, guideState, cancellationToken);
                bool categoryExists = counts.Any(pair =>
                    String.Equals(pair.Key, selectedCategory, StringComparison.OrdinalIgnoreCase));
                string resolvedCategory = categoryExists ? selectedCategory : "Todos";
                List<CatalogItem> filtered = ChannelGuideRules.Filter(liveItems, guideState, resolvedCategory, query, cancellationToken);
                return new SmartGuideRefreshResult {
                    Categories = counts, Items = filtered, SelectedCategory = resolvedCategory
                };
            }, cancellationToken).ContinueWith(task => {
                if (Object.ReferenceEquals(_guideFilterCancellation, current)) _guideFilterCancellation = null;
                current.Dispose();
                if (IsDisposed || _closing || requestVersion != _guideRefreshVersion) return;
                if (task.IsCanceled) return;
                if (task.IsFaulted)
                {
                    Exception error = task.Exception == null ? null : task.Exception.GetBaseException();
                    AppDiagnostics.Write("smart-guide-filter", error);
                    return;
                }

                _guideActiveCategory = task.Result.SelectedCategory;
                _guideFilteredItems = task.Result.Items ?? new List<CatalogItem>();
                RefreshGuideCategories(task.Result.Categories ?? new List<KeyValuePair<string, int>>());

                _guideUpdatingList = true;
                _guideChannels.BeginUpdate();
                _guideChannels.Items.Clear();
                int show = Math.Min(_guideShown, _guideFilteredItems.Count);
                for (int i = 0; i < show; i++)
                {
                    CatalogItem item = _guideFilteredItems[i];
                    string imageKey = GuideImageKey(item);
                    if (!_guideImages.Images.ContainsKey(imageKey))
                        _guideImages.Images.Add(imageKey, CreateGuidePlaceholder(item.Name));
                    ListViewItem row = new ListViewItem(String.Format("{0:000}  {1}", i + 1, item.Name ?? "Canal sem nome")) {
                        Tag = item, ImageKey = imageKey,
                        ToolTipText = String.IsNullOrWhiteSpace(item.Category) ? "Sem categoria" : item.Category
                    };
                    row.SubItems.Add(String.IsNullOrWhiteSpace(item.Category) ? "Outros" : item.Category);
                    _guideChannels.Items.Add(row);
                    if (!String.IsNullOrWhiteSpace(item.Logo)) LoadGuideLogoAsync(item, imageKey);
                }

                if (show > 0 && _guideSelectedItem != null)
                {
                    string selectedKey = ChannelGuideRules.Key(_guideSelectedItem);
                    foreach (ListViewItem row in _guideChannels.Items)
                    {
                        CatalogItem rowItem = row.Tag as CatalogItem;
                        if (rowItem != null && ChannelGuideRules.Key(rowItem) == selectedKey)
                        {
                            row.Selected = true;
                            row.Focused = true;
                            break;
                        }
                    }
                }
                _guideChannels.EndUpdate();
                _guideUpdatingList = false;
                _guideLoadMoreButton.Visible = _guideFilteredItems.Count > show;
                _guideLoadMoreButton.Text = _guideFilteredItems.Count > show
                    ? "MOSTRAR MAIS  (" + (_guideFilteredItems.Count - show).ToString("N0") + ")"
                    : "FIM DA LISTA";
                if (_guideSelectedItem == null && _guideFilteredItems.Count > 0) UpdateGuidePreview();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void RefreshGuideCategories(List<KeyValuePair<string, int>> counts)
        {
            if (_guideCategoryList == null) return;
            _guideCategoryList.SuspendLayout();
            _guideCategoryList.Controls.Clear();
            foreach (KeyValuePair<string, int> pair in counts)
            {
                string category = pair.Key;
                bool selected = String.Equals(category, _guideActiveCategory, StringComparison.OrdinalIgnoreCase);
                Button button = StyledButton(category + "    " + pair.Value.ToString("N0"), selected);
                button.Width = Math.Max(92, _guideCategoryList.ClientSize.Width - 10);
                button.Height = 39;
                button.Font = new Font("Segoe UI", 7.4F, FontStyle.Bold);
                button.AutoEllipsis = true;
                button.TextAlign = ContentAlignment.MiddleLeft;
                button.Padding = new Padding(7, 0, 2, 0);
                _guideToolTips.SetToolTip(button, category);
                button.Click += delegate {
                    _guideActiveCategory = category;
                    _guideShown = 160;
                    RefreshSmartGuide();
                };
                _guideCategoryList.Controls.Add(button);
            }
            _guideCategoryList.ResumeLayout();
        }

        private void UpdateGuidePreview()
        {
            if (_guidePreviewTitle == null || _guideFavoriteButton == null) return;
            if (_guideSelectedItem == null)
            {
                _guidePreviewTitle.Text = "PRÉVIA DO CANAL";
                _guideFavoriteButton.Text = "☆ FAVORITAR";
                _guideEpgStatus.Text = "Selecione um canal. O guia de programação usa o XMLTV configurado na fonte.";
                return;
            }
            _guidePreviewTitle.Text = _guideSelectedItem.Name ?? "Canal selecionado";
            _guideFavoriteButton.Text = ChannelGuideRules.IsFavorite(_state, _guideSelectedItem)
                ? "★ REMOVER DOS FAVORITOS" : "☆ ADICIONAR AOS FAVORITOS";
            _guideEpgStatus.Text = "Categoria: " +
                (String.IsNullOrWhiteSpace(_guideSelectedItem.Category) ? "Outros" : _guideSelectedItem.Category) +
                "  ·  " + BuildEpgSummary(_guideSelectedItem);
        }

        private string BuildEpgSummary(CatalogItem item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.TvgId))
                return "Canal sem tvg-id; não foi possível associar a programação XMLTV.";
            if (_epgLoading) return "Carregando programação XMLTV…";
            List<EpgProgram> programs;
            if (!_epgByChannel.TryGetValue(item.TvgId.Trim(), out programs) || programs == null || programs.Count == 0)
                return "Sem EPG para este canal. Configure um endereço XMLTV na fonte.";
            DateTime now = DateTime.UtcNow;
            EpgProgram current = programs.FirstOrDefault(program => program.StartUtc <= now && program.StopUtc > now);
            EpgProgram next = programs.Where(program => program.StartUtc > now).OrderBy(program => program.StartUtc).FirstOrDefault();
            if (current != null)
            {
                string summary = "AGORA: " + current.Title + " · até " + current.StopUtc.ToLocalTime().ToString("HH:mm");
                if (next != null) summary += "  |  A SEGUIR: " + next.Title + " · " + next.StartUtc.ToLocalTime().ToString("HH:mm");
                return summary;
            }
            if (next != null)
                return "A SEGUIR: " + next.Title + " · " + next.StartUtc.ToLocalTime().ToString("HH:mm");
            return "Sem programação XMLTV para as próximas horas.";
        }

        private void LoadEpgForSources()
        {
            if (IsDisposed || _closing || _state == null) return;
            CancellationTokenSource previous = _epgLoadCancellation;
            if (previous != null) previous.Cancel();
            List<Source> sources = (_state.Sources ?? new List<Source>())
                .Where(source => source != null && !String.IsNullOrWhiteSpace(source.EpgAddress))
                .Select(source => new Source {
                    Id = source.Id, Name = source.Name, EpgAddress = source.EpgAddress,
                    UserAgent = source.UserAgent, Referer = source.Referer
                })
                .ToList();
            if (sources.Count == 0)
            {
                _epgLoadCancellation = null;
                _epgByChannel = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
                _epgLoading = false;
                if (_section == "Live") UpdateGuidePreview();
                return;
            }

            CancellationTokenSource current = new CancellationTokenSource();
            _epgLoadCancellation = current;
            CancellationToken token = current.Token;
            _epgLoading = true;
            if (_section == "Live") UpdateGuidePreview();

            Task.Run(() => EpgCatalog.Load(sources, token), token).ContinueWith(task =>
            {
                bool isLatestRequest = Object.ReferenceEquals(_epgLoadCancellation, current);
                if (isLatestRequest) _epgLoadCancellation = null;
                current.Dispose();
                if (IsDisposed || _closing || !isLatestRequest) return;
                if (task.IsCanceled) return;
                if (task.IsFaulted)
                {
                    AppDiagnostics.Write("epg-index", task.Exception == null ? null : task.Exception.GetBaseException());
                    _epgByChannel = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
                }
                else _epgByChannel = task.Result;
                _epgLoading = false;
                if (_section == "Live") UpdateGuidePreview();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void PersistGuideState()
        {
            if (_state == null || _closing) return;
            AppState snapshot = new AppState {
                Sources = _state.Sources.ToList(),
                Items = _state.Items.ToList(),
                FavoriteItemKeys = (_state.FavoriteItemKeys ?? new List<string>()).ToList(),
                RecentItemKeys = (_state.RecentItemKeys ?? new List<string>()).ToList()
            };
            Task.Run(() => {
                try { AppStore.Save(snapshot); }
                catch (Exception ex) { AppDiagnostics.Write("guide-state-save", ex); }
            });
        }

        private string GuideImageKey(CatalogItem item)
        {
            string logo = (item == null ? "" : item.Logo ?? "").Trim();
            if (logo.Length == 0)
            {
                string initial = String.IsNullOrWhiteSpace(item == null ? null : item.Name)
                    ? "?" : item.Name.Trim().Substring(0, 1).ToUpperInvariant();
                return "placeholder-" + initial;
            }
            return GuideImageKeyForUrl(logo);
        }

        private static string GuideImageKeyForUrl(string url)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(url ?? ""))).Replace("-", "").Substring(0, 24);
        }

        private Image CreateGuidePlaceholder(string name)
        {
            Bitmap bitmap = new Bitmap(36, 36, PixelFormat.Format32bppPArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (LinearGradientBrush fill = new LinearGradientBrush(new Rectangle(0, 0, 36, 36),
                Color.FromArgb(68, 47, 93), Color.FromArgb(24, 62, 57), 45F))
            using (Font font = new Font("Segoe UI Semibold", 13F, FontStyle.Bold))
            using (SolidBrush text = new SolidBrush(Color.FromArgb(239, 230, 255)))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.FillEllipse(fill, 1, 1, 34, 34);
                string initial = String.IsNullOrWhiteSpace(name) ? "?" : name.Trim().Substring(0, 1).ToUpperInvariant();
                SizeF size = graphics.MeasureString(initial, font);
                graphics.DrawString(initial, font, text, (36 - size.Width) / 2F, (36 - size.Height) / 2F);
            }
            return bitmap;
        }

        private void LoadGuideLogoAsync(CatalogItem item, string imageKey)
        {
            string url = (item == null ? "" : item.Logo ?? "").Trim();
            if (url.Length == 0 || _guideLogoLoaded.Contains(url) || !_guideLogoPending.Add(url)) return;
            Task.Run(() => {
                Image thumbnail = null;
                bool slot = false;
                try
                {
                    slot = _guideLogoSlots.Wait(5000);
                    if (!slot) return;
                    Uri uri;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
                    request.Method = "GET"; request.Timeout = 5000; request.ReadWriteTimeout = 5000;
                    request.AllowAutoRedirect = true; request.UserAgent = "XenaTV-Windows/0.1";
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK || String.IsNullOrEmpty(response.ContentType) ||
                            !response.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                            response.ContentLength > 2 * 1024 * 1024) return;
                        using (Stream input = response.GetResponseStream())
                        using (MemoryStream output = new MemoryStream())
                        {
                            byte[] buffer = new byte[8192]; int total = 0, read;
                            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                total += read;
                                if (total > 2 * 1024 * 1024) return;
                                output.Write(buffer, 0, read);
                            }
                            output.Position = 0;
                            using (Image decoded = Image.FromStream(output))
                            {
                                if (decoded.Width <= 0 || decoded.Height <= 0 || decoded.Width > 4000 ||
                                    decoded.Height > 4000 || (long)decoded.Width * decoded.Height > 6000000L) return;
                                Bitmap small = new Bitmap(36, 36, PixelFormat.Format32bppPArgb);
                                using (Graphics graphics = Graphics.FromImage(small))
                                {
                                    graphics.Clear(Color.FromArgb(26, 22, 35));
                                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    float scale = Math.Min(32F / decoded.Width, 32F / decoded.Height);
                                    int width = Math.Max(1, (int)(decoded.Width * scale));
                                    int height = Math.Max(1, (int)(decoded.Height * scale));
                                    graphics.DrawImage(decoded, new Rectangle((36 - width) / 2, (36 - height) / 2, width, height));
                                }
                                thumbnail = small;
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (slot) _guideLogoSlots.Release();
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke((Action)delegate {
                                _guideLogoPending.Remove(url);
                                if (thumbnail != null && _guideImages != null && !_closing)
                                {
                                    while (_guideLogoLoaded.Count >= MaxGuideLogoEntries && _guideLogoOrder.First != null)
                                    {
                                        string oldestUrl = _guideLogoOrder.First.Value;
                                        _guideLogoOrder.RemoveFirst();
                                        _guideLogoOrderNodes.Remove(oldestUrl);
                                        if (_guideLogoLoaded.Remove(oldestUrl))
                                        {
                                            string oldestKey = GuideImageKeyForUrl(oldestUrl);
                                            if (_guideImages.Images.ContainsKey(oldestKey))
                                                _guideImages.Images.RemoveByKey(oldestKey);
                                        }
                                    }
                                    if (_guideImages.Images.ContainsKey(imageKey))
                                        _guideImages.Images.RemoveByKey(imageKey);
                                    _guideImages.Images.Add(imageKey, thumbnail);
                                    _guideLogoLoaded.Add(url);
                                    LinkedListNode<string> logoNode = _guideLogoOrder.AddLast(url);
                                    _guideLogoOrderNodes[url] = logoNode;
                                    if (_guideChannels != null) _guideChannels.Invalidate();
                                }
                                else if (thumbnail != null) thumbnail.Dispose();
                            });
                        }
                        catch { if (thumbnail != null) thumbnail.Dispose(); }
                    }
                    else if (thumbnail != null) thumbnail.Dispose();
                }
            });
        }

        private async Task LoadStateAsync()
        {
            try
            {
                AppState loaded = await Task.Run(() => AppStore.Load());
                if (IsDisposed || _closing) return;
                _state = loaded ?? new AppState();
                _state.Normalize();
                _stateLoading = false;
                LoadEpgForSources();
                ApplySectionLayout();
                SetImportControls(true);
                _status.Text = _state.Items.Count == 0
                    ? "Pronto. Adicione uma playlist M3U ou uma fonte Xtream."
                    : "Catálogo restaurado: " + _state.Items.Count.ToString("N0") + " itens em " + _state.Sources.Count.ToString("N0") + " fontes.";
                RefreshCatalogAsync(true);
            }
            catch (Exception ex)
            {
                if (IsDisposed || _closing) return;
                _stateLoading = false;
                _stateLoadFailed = true;
                AppDiagnostics.Write("startup-load", ex);
                SetImportControls(false, false);
                _status.Text = "Não foi possível abrir o catálogo local. Dados preservados; aplicativo em modo seguro.";
                MessageBox.Show(this,
                    "O catálogo local não pôde ser carregado. O arquivo original foi preservado e nenhuma importação será permitida para evitar sobrescrever seus dados.\n\nDetalhe: " + AppDiagnostics.SafeSummary(ex),
                    "XenaTV · Catálogo local", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void AddNav(FlowLayoutPanel nav, string caption, string key)
        {
            Button button = StyledButton(caption, key == _section);
            _sectionButtons[key] = button;
            float initialSelection = key == _section ? 1F : 0F;
            _navigationProgress[key] = initialSelection;
            _navigationTargets[key] = initialSelection;
            button.Width = 198; button.TextAlign = ContentAlignment.MiddleLeft; button.Padding = new Padding(14, 0, 4, 0); button.Click += delegate {
                CancelEpisodeLoad();
                _focusedSeriesSourceId = null; _focusedSeriesId = null;
                _section = key; _sectionTitle.Text = caption; UpdateNavigationSelection(); ApplySectionLayout(); RefreshCatalogAsync(true);
            };
            nav.Controls.Add(button);
        }

        private void UpdateNavigationSelection()
        {
            foreach (string key in _sectionButtons.Keys)
                _navigationTargets[key] = String.Equals(key, _section, StringComparison.Ordinal) ? 1F : 0F;
            if (_sectionButtons.Count > 0) _navigationTimer.Start();
        }

        private void AnimateNavigationSelection(object sender, EventArgs e)
        {
            bool stillAnimating = false;
            foreach (KeyValuePair<string, Button> entry in _sectionButtons)
            {
                if (entry.Value == null || entry.Value.IsDisposed) continue;
                float current = _navigationProgress.ContainsKey(entry.Key) ? _navigationProgress[entry.Key] : 0F;
                float target = _navigationTargets.ContainsKey(entry.Key) ? _navigationTargets[entry.Key] : 0F;
                float difference = target - current;
                if (Math.Abs(difference) < 0.025F) current = target;
                else { current += difference * 0.24F; stillAnimating = true; }
                _navigationProgress[entry.Key] = current;
                entry.Value.BackColor = BlendNavigationColor(Color.FromArgb(29, 25, 39), Color.FromArgb(79, 53, 117), current);
                entry.Value.FlatAppearance.BorderColor = BlendNavigationColor(Color.FromArgb(57, 49, 70), Color.FromArgb(132, 92, 184), current);
            }
            if (!stillAnimating) _navigationTimer.Stop();
        }

        private static Color BlendNavigationColor(Color from, Color to, float amount)
        {
            float t = Math.Max(0F, Math.Min(1F, amount));
            return Color.FromArgb(
                (int)(from.A + (to.A - from.A) * t),
                (int)(from.R + (to.R - from.R) * t),
                (int)(from.G + (to.G - from.G) * t),
                (int)(from.B + (to.B - from.B) * t));
        }

        private Button StyledButton(string text, bool primary)
        {
            Button button = new Button {
                Text = text, Height = 42, Margin = new Padding(3, 3, 3, 9),
                FlatStyle = FlatStyle.Flat, ForeColor = Color.FromArgb(242, 238, 249),
                BackColor = primary ? Color.FromArgb(91, 61, 133) : Color.FromArgb(27, 24, 36),
                Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold), Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(111, 76, 157) : Color.FromArgb(47, 39, 61);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(67, 49, 91);
            Action applyRoundedShape = delegate {
                if (button.Width < 2 || button.Height < 2) return;
                GraphicsPath path = new GraphicsPath();
                int radius = Math.Min(12, button.Height / 2);
                int diameter = radius * 2;
                path.AddArc(0, 0, diameter, diameter, 180, 90);
                path.AddArc(button.Width - diameter, 0, diameter, diameter, 270, 90);
                path.AddArc(button.Width - diameter, button.Height - diameter, diameter, diameter, 0, 90);
                path.AddArc(0, button.Height - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                Region previous = button.Region;
                button.Region = new Region(path);
                path.Dispose();
                if (previous != null) previous.Dispose();
            };
            button.Resize += delegate { applyRoundedShape(); };
            applyRoundedShape();
            return button;
        }

        private void RefreshCatalogAsync(bool refreshCategories = false)
        {
            if (IsDisposed) return;
            if (refreshCategories) _categoriesNeedRefresh = true;
            bool updateCategories = _categoriesNeedRefresh;
            string section = _section;
            string query = _search.Text.Trim();
            string category = _category.SelectedIndex <= 0 ? "" : Convert.ToString(_category.SelectedItem);
            string focusedSourceId = _focusedSeriesSourceId;
            string focusedSeriesId = _focusedSeriesId;
            List<CatalogItem> snapshot = _state.Items.ToList();
            CancellationTokenSource previous = _catalogFilterCancellation;
            if (previous != null) previous.Cancel();
            CancellationTokenSource current = new CancellationTokenSource();
            _catalogFilterCancellation = current;
            int requestVersion = ++_catalogRefreshVersion;
            Task.Run(() => {
                CatalogRefreshResult result = new CatalogRefreshResult();
                if (String.Equals(section, "Home", StringComparison.Ordinal))
                {
                    string normalizedQuery = (query ?? "").Trim();
                    result.Items = snapshot.Where(item =>
                        item != null && (item.Type == "Movie" || item.Type == "Episode" || item.Type == "Series") &&
                        (normalizedQuery.Length == 0 ||
                         (item.Name ?? "").IndexOf(normalizedQuery, StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (item.Category ?? "").IndexOf(normalizedQuery, StringComparison.OrdinalIgnoreCase) >= 0))
                        .ToList();
                    result.Categories = new List<string>();
                    result.SelectedCategory = "";
                }
                else
                {
                    if (updateCategories)
                    {
                        result.Categories = CatalogView.Categories(snapshot, section, current.Token, focusedSourceId, focusedSeriesId);
                        category = CatalogView.ResolveCategory(result.Categories, category);
                        result.SelectedCategory = category;
                    }
                    result.Items = CatalogView.Filter(snapshot, section, category, query, current.Token, focusedSourceId, focusedSeriesId);
                }
                return result;
            }, current.Token).ContinueWith(task => {
                if (Object.ReferenceEquals(_catalogFilterCancellation, current)) _catalogFilterCancellation = null;
                current.Dispose();
                if (IsDisposed || requestVersion != _catalogRefreshVersion) return;
                if (task.IsCanceled) return;
                if (task.IsFaulted)
                {
                    Exception error = task.Exception == null ? null : task.Exception.GetBaseException();
                    string logPath = AppDiagnostics.Write("catalog-filter", error);
                    string detail = error == null ? "erro desconhecido" : AppDiagnostics.SafeSummary(error);
                    _status.Text = "Não foi possível atualizar a lista: " + detail +
                        (logPath == null ? " · log indisponível" : " · diagnóstico salvo localmente");
                    return;
                }
                _visible = task.Result.Items;
                _grid.Items = _visible;
                UpdateHero();
                if (_section == "Home") RefreshHomeDashboard();
                if (_section == "Live") RefreshSmartGuide();
                _status.Text = _visible.Count == 0
                    ? "Sem conteúdo nesta área. Importe uma fonte M3U ou Xtream para começar."
                    : _visible.Count.ToString("N0") + " itens · busca e filtro aplicados localmente";
                if (updateCategories)
                {
                    RefreshCategories(task.Result.Categories, task.Result.SelectedCategory);
                    _categoriesNeedRefresh = false;
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void UpdateHero()
        {
            if (_visible.Count == 0)
            {
                _heroTitle.Text = _state.Items.Count == 0 ? "Sua próxima história começa aqui" : "Nenhum resultado nesta área";
                _heroSubtitle.Text = _state.Items.Count == 0
                    ? "Importe uma fonte M3U ou Xtream para carregar seu catálogo."
                    : "Tente outra categoria ou ajuste a busca.";
                return;
            }
            CatalogItem featured = _visible[0];
            _heroTitle.Text = featured.Name;
            _heroSubtitle.Text = DisplayType(featured.Type) + " · " + (String.IsNullOrWhiteSpace(featured.Category) ? "Sem categoria" : featured.Category) +
                " · " + _visible.Count.ToString("N0") + " itens nesta área";
        }

        private void CancelCatalogFilter()
        {
            CancellationTokenSource active = _catalogFilterCancellation;
            _catalogFilterCancellation = null;
            if (active != null) active.Cancel();
        }

        private void RefreshCategories(List<string> categories, string preferredCategory)
        {
            string previous = preferredCategory ?? "";
            _updatingCategories = true;
            _category.BeginUpdate(); _category.Items.Clear(); _category.Items.Add("Todas as categorias");
            foreach (string item in categories) _category.Items.Add(item);
            int index = String.IsNullOrEmpty(previous) ? 0 : _category.Items.IndexOf(previous);
            _category.SelectedIndex = index < 0 ? 0 : index;
            _category.EndUpdate();
            _updatingCategories = false;
        }

        private async Task AddM3uFileAsync()
        {
            using (OpenFileDialog dialog = new OpenFileDialog { Filter = "Playlists M3U (*.m3u;*.m3u8;*.txt)|*.m3u;*.m3u8;*.txt|Todos os arquivos (*.*)|*.*", CheckFileExists = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Source source = new Source { Id = Guid.NewGuid().ToString("N"), Kind = "M3U_FILE", Address = dialog.FileName, Name = Path.GetFileNameWithoutExtension(dialog.FileName) };
                await ImportSourceAsync(source);
            }
        }

        private async Task AddM3uUrlAsync()
        {
            using (M3uUrlDialog dialog = new M3uUrlDialog())
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Source source = new Source { Id = Guid.NewGuid().ToString("N"), Kind = "M3U_URL", Name = dialog.SourceName, Address = dialog.Address, UserAgent = dialog.UserAgent, Referer = dialog.Referer, EpgAddress = dialog.EpgAddress };
                await ImportSourceAsync(source);
            }
        }

        private async Task AddXtreamAsync()
        {
            using (XtreamDialog dialog = new XtreamDialog())
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Source source = new Source { Id = Guid.NewGuid().ToString("N"), Kind = "XTREAM", Name = dialog.SourceName, Address = dialog.Address, UserName = dialog.UserName, Secret = dialog.Secret, UserAgent = dialog.UserAgent, Referer = dialog.Referer, EpgAddress = dialog.EpgAddress };
                await ImportSourceAsync(source);
            }
        }

        private async Task ImportSourceAsync(Source incoming)
        {
            if (_stateLoading || _stateLoadFailed || _importCancellation != null || _reclassifying || _loadingEpisodes) return;
            _importCancellation = new CancellationTokenSource();
            CancellationToken importToken = _importCancellation.Token;
            SetImportControls(false);
            _status.Text = "Importando em segundo plano… a interface continua disponível.";
            try
            {
                Source prior = _state.Sources.FirstOrDefault(s => SourceIdentity.Same(s, incoming));
                if (prior != null)
                {
                    incoming.Id = prior.Id;
                    if (String.IsNullOrWhiteSpace(incoming.EpgAddress))
                        incoming.EpgAddress = prior.EpgAddress;
                }
                List<CatalogItem> imported = await Task.Run(() => CatalogImport.Import(incoming, importToken, ReportImportProgress));
                importToken.ThrowIfCancellationRequested();
                if (imported.Count == 0) throw new InvalidDataException("A fonte não retornou itens importáveis.");
                _cancelImportButton.Enabled = false;
                _status.Text = "Importação concluída. Salvando catálogo protegido…";
                AppState candidate = new AppState();
                candidate.Sources = _state.Sources.Where(s => s.Id != incoming.Id).ToList();
                candidate.Sources.Add(incoming);
                candidate.Items = _state.Items.Where(i => i.SourceId != incoming.Id).ToList();
                candidate.Items.AddRange(imported);
                candidate.FavoriteItemKeys = (_state.FavoriteItemKeys ?? new List<string>()).ToList();
                candidate.RecentItemKeys = (_state.RecentItemKeys ?? new List<string>()).ToList();
                importToken.ThrowIfCancellationRequested();
                await Task.Run(() => AppStore.Save(candidate));
                _state = candidate;
                LoadEpgForSources();
                RefreshCatalogAsync(true);
                _status.Text = "Importação concluída: " + imported.Count.ToString("N0") + " itens. Catálogo salvo de forma protegida.";
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) _status.Text = "Importação cancelada. O catálogo anterior foi preservado.";
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                string logPath = AppDiagnostics.Write("import", ex, incoming);
                string detail = AppDiagnostics.SafeSummary(ex, incoming);
                _status.Text = "Importação não concluída: " + detail + " Catálogo anterior preservado.";
                string logNotice = logPath == null ? "\nO log diagnóstico não pôde ser gravado." : "\nDiagnóstico local: " + logPath;
                MessageBox.Show(this, "A importação falhou: " + detail + "\nO catálogo anterior foi preservado." + logNotice,
                    "XenaTV · Importação", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (_importCancellation != null) { _importCancellation.Dispose(); _importCancellation = null; }
                if (!IsDisposed) SetImportControls(true);
            }
        }

        private void ReportImportProgress(int count)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate {
                    if (_importCancellation != null && !_importCancellation.IsCancellationRequested)
                        _status.Text = "Importando em segundo plano… " + count.ToString("N0") + " itens processados. Você pode cancelar.";
                }));
            }
            catch { }
        }

        private async Task ReclassifyItemAsync(CatalogItem item, string newType)
        {
            if (_stateLoading || _stateLoadFailed || item == null || _importCancellation != null || _reclassifying || _loadingEpisodes) return;
            _reclassifying = true;
            try
            {
                AppState candidate = CatalogReclassification.ChangeType(_state, item, newType);
                await Task.Run(() => AppStore.Save(candidate));
                if (IsDisposed) return;
                _state = candidate;
                RefreshCatalogAsync(true);
                _status.Text = "Classificação salva: " + item.Name + " → " + DisplayType(newType) + ".";
            }
            catch (Exception ex)
            {                if (IsDisposed) return;
                Source source = _state.Sources.FirstOrDefault(s => s.Id == item.SourceId);
                string logPath = AppDiagnostics.Write("catalog-reclassify", ex, source, item);
                string detail = AppDiagnostics.SafeSummary(ex, source, item);
                _status.Text = "Não foi possível salvar a classificação: " + detail;
                string logNotice = logPath == null ? "" : "\nDiagnóstico local: " + logPath;
                MessageBox.Show(this, "A classificação não foi alterada. " + detail + logNotice,
                    "XenaTV · Catálogo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _reclassifying = false; }
        }

        private void SetImportControls(bool enabled, bool waitCursor = true)
        {
            foreach (Button button in _importButtons) button.Enabled = enabled;
            if (_cancelImportButton != null) _cancelImportButton.Enabled = !enabled && _importCancellation != null;
            UseWaitCursor = waitCursor && !enabled;
        }

        private void CancelEpisodeLoad()
        {
            CancellationTokenSource active = _episodeCancellation;
            if (active != null && !active.IsCancellationRequested) active.Cancel();
        }

        private async Task PlayOrOpenSeriesAsync(CatalogItem item)
        {
            if (_stateLoading || _stateLoadFailed || item == null) return;
            if (item.Type == "Series" && String.IsNullOrWhiteSpace(item.Url))
            {
                if (_loadingEpisodes || _importCancellation != null || _reclassifying) return;
                Source source = _state.Sources.FirstOrDefault(s => s.Id == item.SourceId);
                if (source == null) return;
                if (!String.Equals(source.Kind, "XTREAM", StringComparison.Ordinal))
                {
                    _section = "Series";
                    _sectionTitle.Text = "SÉRIES · " + item.Name;
                    _focusedSeriesSourceId = item.SourceId;
                    _focusedSeriesId = item.ProviderId;
                    UpdateNavigationSelection();
                    RefreshCatalogAsync(true);
                    int availableEpisodes = _state.Items.Count(candidate =>
                        candidate.Type == "Episode" &&
                        String.Equals(candidate.SourceId, item.SourceId, StringComparison.Ordinal) &&
                        String.Equals(candidate.ParentId, item.ProviderId, StringComparison.Ordinal));
                    _status.Text = availableEpisodes.ToString("N0") + " episódios nesta série.";
                    return;
                }
                _loadingEpisodes = true;
                CancellationTokenSource episodeCancellation = new CancellationTokenSource();
                _episodeCancellation = episodeCancellation;
                CancellationToken episodeToken = episodeCancellation.Token;
                _catalogRefreshVersion++;
                CancelCatalogFilter();
                _status.Text = "Carregando episódios da série…";
                try
                {
                    List<CatalogItem> episodes = await Task.Run(() => CatalogImport.LoadEpisodes(source, item.ProviderId, item.Name, episodeToken), episodeToken);
                    episodeToken.ThrowIfCancellationRequested();
                    if (IsDisposed) return;
                    if (episodes.Count == 0) throw new InvalidDataException("O provedor não retornou episódios para esta série.");
                    AppState candidate = CatalogMerge.ReplaceEpisodes(_state, item.SourceId, item.ProviderId, episodes);
                    episodeToken.ThrowIfCancellationRequested();
                    await Task.Run(() => AppStore.Save(candidate));
                    if (IsDisposed) return;
                    // Once persistence starts it must be reflected in memory even if navigation changes.
                    _state = candidate;
                    if (episodeToken.IsCancellationRequested || _section != "Series")
                    {
                        RefreshCatalogAsync(true);
                        _status.Text = episodes.Count.ToString("N0") + " episódios salvos. A navegação atual foi mantida.";
                        return;
                    }
                    _sectionTitle.Text = "SÉRIES · " + item.Name;
                    UpdateNavigationSelection();
                    _focusedSeriesSourceId = item.SourceId;
                    _focusedSeriesId = item.ProviderId;
                    RefreshCatalogAsync(true);
                    _status.Text = episodes.Count.ToString("N0") + " episódios carregados.";
                }
                catch (OperationCanceledException)
                {
                    if (!IsDisposed && !_closing) _status.Text = "Carregamento de episódios cancelado.";
                }
                catch (Exception ex)
                {
                    if (IsDisposed || _closing) return;
                    string logPath = AppDiagnostics.Write("series-episodes", ex, source, item);
                    string detail = AppDiagnostics.SafeSummary(ex, source, item);
                    _status.Text = "Falha ao carregar episódios: " + detail + " Catálogo preservado.";
                    string logNotice = logPath == null ? "\nO log diagnóstico não pôde ser gravado." : "\nDiagnóstico local: " + logPath;
                    MessageBox.Show(this, "Não foi possível carregar os episódios: " + detail + "\nO catálogo anterior foi preservado." + logNotice,
                        "XenaTV · Séries", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    _loadingEpisodes = false;
                    if (Object.ReferenceEquals(_episodeCancellation, episodeCancellation)) _episodeCancellation = null;
                    episodeCancellation.Dispose();
                }
                return;
            }
            if (String.IsNullOrWhiteSpace(item.Url)) return;
            try
            {
                if (_playingItem != null)
                {
                    UpdatePlaybackProgress();
                    PersistPlaybackProgress(true);
                }
                LibVlcPlayer.Play(item, _video.Handle);
                _playingItem = item;
                _pendingResumeRestoreKey = ChannelGuideRules.Key(item);
                _resumeRestoreAttempts = 0;
                _resumeRestoreFailedKey = null;
                if (item.Type == "Movie" || item.Type == "Episode")
                {
                    ChannelGuideRules.RememberRecent(_state, item);
                    AppState recentSnapshot = new AppState {
                        Sources = _state.Sources.ToList(), Items = _state.Items.ToList(),
                        FavoriteItemKeys = _state.FavoriteItemKeys.ToList(), RecentItemKeys = _state.RecentItemKeys.ToList()
                    };
                    Task.Run(() => {
                        try { AppStore.Save(recentSnapshot); }
                        catch (Exception saveError) { AppDiagnostics.Write("recent-state-save", saveError); }
                    });
                }
                RefreshHomeDashboard();
                _playerErrorReported = false;
                _playerPauseReset();
                _playerStatus.ForeColor = Color.FromArgb(216, 184, 126);
                _playerStatus.Text = "Solicitação enviada ao LibVLC · abrindo mídia…";
            }
            catch (Exception ex)
            {
                string logPath = AppDiagnostics.Write("player-start", ex, null, item);
                string detail = AppDiagnostics.SafeSummary(ex, null, item);
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(224, 137, 137);
                _playerStatus.Text = "Falha ao iniciar: " + detail;
                string logNotice = logPath == null ? "\nO log diagnóstico não pôde ser gravado." : "\nDiagnóstico local: " + logPath;
                MessageBox.Show(this, "O player não iniciou a mídia: " + detail + logNotice,
                    "XenaTV · Player", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        internal static bool NeedsResumeRestore(long currentPositionMs, long savedPositionMs)
        {
            return savedPositionMs > 15000 && currentPositionMs >= 0 && currentPositionMs + 3000 < savedPositionMs;
        }

        private void UpdatePlaybackProgress()
        {
            if (_playingItem == null || (_playingItem.Type != "Movie" && _playingItem.Type != "Episode")) return;
            int state = LibVlcPlayer.State();
            if (state != 3 && state != 4) return;
            string key = ChannelGuideRules.Key(_playingItem);
            long position = LibVlcPlayer.TimeMs();
            long duration = LibVlcPlayer.LengthMs();

            if (!String.IsNullOrWhiteSpace(_pendingResumeRestoreKey) &&
                String.Equals(_pendingResumeRestoreKey, key, StringComparison.Ordinal) && state == 3)
            {
                if (duration <= 0) return;
                PlaybackProgressEntry saved;
                if (_playbackProgress.TryGetValue(key, out saved) && saved.PositionMs > 15000 &&
                    saved.DurationMs > 0 && saved.PositionMs < saved.DurationMs - 30000 &&
                    NeedsResumeRestore(position, saved.PositionMs))
                {
                    if (_resumeRestoreAttempts < 8)
                    {
                        _resumeRestoreAttempts++;
                        LibVlcPlayer.SetTimeMs(saved.PositionMs);
                        return;
                    }
                    // Some network streams report Playing but do not support seeking.
                    // Preserve the previous checkpoint until the viewer has watched 15 seconds.
                    _resumeRestoreFailedKey = key;
                }
                _pendingResumeRestoreKey = null;
                _resumeRestoreAttempts = 0;
            }

            if (String.Equals(_resumeRestoreFailedKey, key, StringComparison.Ordinal))
            {
                if (position < 15000) return;
                _resumeRestoreFailedKey = null;
            }
            if (position < 0 || duration <= 0 || position >= duration) return;
            PlaybackProgressEntry entry;
            if (!_playbackProgress.TryGetValue(key, out entry))
            {
                entry = new PlaybackProgressEntry { ItemKey = key };
                _playbackProgress[key] = entry;
            }
            entry.PositionMs = position;
            entry.DurationMs = duration;
            entry.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
            long now = DateTime.UtcNow.Ticks;
            if (now - _lastProgressSaveUtcTicks >= TimeSpan.FromSeconds(12).Ticks)
                PersistPlaybackProgress(false);
            if (now - _lastResumeUiRefreshUtcTicks >= TimeSpan.FromSeconds(5).Ticks)
            {
                _lastResumeUiRefreshUtcTicks = now;
                // Progress changes only affect Continue Watching; avoid rebuilding the hero,
                // episode list and recommendation cards on every five-second player tick.
                if (_section == "Home") RefreshHomeResumeList(_visible);
            }
        }

        private void PersistPlaybackProgress(bool force)
        {
            if (_playbackProgress.Count == 0) return;
            long now = DateTime.UtcNow.Ticks;
            if (!force && now - _lastProgressSaveUtcTicks < TimeSpan.FromSeconds(12).Ticks) return;
            _lastProgressSaveUtcTicks = now;
            List<PlaybackProgressEntry> snapshot = _playbackProgress.Values
                .OrderByDescending(entry => entry.UpdatedUtcTicks).Take(1000)
                .Select(entry => new PlaybackProgressEntry {
                    ItemKey = entry.ItemKey, PositionMs = entry.PositionMs,
                    DurationMs = entry.DurationMs, UpdatedUtcTicks = entry.UpdatedUtcTicks
                }).ToList();
            if (force)
            {
                try { PlaybackProgressStore.Save(snapshot); }
                catch (Exception ex) { AppDiagnostics.Write("playback-progress-save", ex); }
            }
            else
                Task.Run(() => {
                    try { PlaybackProgressStore.Save(snapshot); }
                    catch (Exception ex) { AppDiagnostics.Write("playback-progress-save", ex); }
                });
        }

        private void _playerPauseReset()
        {
            if (_playPauseButton != null) _playPauseButton.Text = "▶ / ⏸";
        }

        private void UpdatePlayerState()
        {
            if (!LibVlcPlayer.Available) return;
            UpdatePlaybackProgress();
            RefreshSeekBar();
            int volume = LibVlcPlayer.Volume();
            if (!_volumeBar.Focused && volume >= _volumeBar.Minimum && volume <= _volumeBar.Maximum && _volumeBar.Value != volume)
                _volumeBar.Value = volume;
            int state = LibVlcPlayer.State();
            if (state == 1 || state == 2)
            {
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(216, 184, 126);
                _playerStatus.Text = state == 1 ? "Abrindo mídia…" : "Carregando buffer…";
            }
            else if (state == 3 && _playingItem != null)
            {
                _playPauseButton.Text = "⏸  PAUSAR";
                _playerStatus.ForeColor = Color.FromArgb(137, 211, 174);
                _playerStatus.Text = "Reproduzindo: " + _playingItem.Name;
            }
            else if (state == 4 && _playingItem != null)
            {
                _playPauseButton.Text = "▶  RETOMAR";
                _playerStatus.ForeColor = Color.FromArgb(190, 171, 224);
                _playerStatus.Text = "Pausado: " + _playingItem.Name;
            }
            else if (state == 5)
            {
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(183, 174, 198);
                _playerStatus.Text = "Reprodução parada.";
            }
            else if (state == 6)
            {
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(137, 211, 174);
                _playerStatus.Text = "Reprodução concluída.";
            }
            else if (state == 7 && !_playerErrorReported)
            {
                _playerErrorReported = true;
                string type = _playingItem == null ? "desconhecido" : _playingItem.Type;
                string nativeError = AppDiagnostics.Sanitize(LibVlcPlayer.LastError(), null, _playingItem).Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (nativeError.Length > 320) nativeError = nativeError.Substring(0, 320) + "…";
                string detail = String.IsNullOrWhiteSpace(nativeError) ? "O runtime não forneceu detalhes adicionais." : nativeError;
                string logPath = AppDiagnostics.Write("player-state-error", null, null, _playingItem, "LibVLC state=7; media-type=" + type + "; detail=" + detail);
                _playPauseButton.Text = "▶ / ⏸";
                _playerStatus.ForeColor = Color.FromArgb(224, 137, 137);
                _playerStatus.Text = "Falha de reprodução: " + detail;
                string logNotice = logPath == null ? "\nO log diagnóstico não pôde ser gravado." : "\nDiagnóstico local: " + logPath;
                MessageBox.Show(this, "O LibVLC aceitou a solicitação, mas depois informou falha de reprodução. Tipo: " + type + ". Detalhe: " + detail + logNotice,
                    "XenaTV · Player", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowAudioTracks(Control anchor)
        {
            if (_playingItem == null || !LibVlcPlayer.Available)
            {
                MessageBox.Show(this, "Inicie um canal, filme ou episódio antes de escolher a faixa de áudio.",
                    "XenaTV · Áudio", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<LibVlcTrackOption> tracks;
            try { tracks = LibVlcPlayer.AudioTracks(); }
            catch (Exception ex)
            {
                AppDiagnostics.Write("audio-track-list", ex, null, _playingItem);
                MessageBox.Show(this, "Não foi possível consultar as faixas de áudio desta mídia.",
                    "XenaTV · Áudio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ContextMenuStrip menu = new ContextMenuStrip();
            int current = LibVlcPlayer.CurrentAudioTrack();
            if (tracks.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("Nenhuma faixa alternativa disponível") { Enabled = false });
            foreach (LibVlcTrackOption track in tracks)
            {
                LibVlcTrackOption selected = track;
                ToolStripMenuItem option = new ToolStripMenuItem(track.Name) { Checked = track.Id == current };
                option.Click += delegate {
                    if (LibVlcPlayer.SetAudioTrack(selected.Id))
                        _playerStatus.Text = "Áudio: " + selected.Name;
                    else
                        MessageBox.Show(this, "O LibVLC não conseguiu trocar a faixa de áudio.",
                            "XenaTV · Áudio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                };
                menu.Items.Add(option);
            }
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        private void ShowSubtitleTracks(Control anchor)
        {
            if (_playingItem == null || !LibVlcPlayer.Available)
            {
                MessageBox.Show(this, "Inicie um canal, filme ou episódio antes de escolher legendas.",
                    "XenaTV · Legendas", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<LibVlcTrackOption> tracks;
            try { tracks = LibVlcPlayer.SubtitleTracks(); }
            catch (Exception ex)
            {
                AppDiagnostics.Write("subtitle-track-list", ex, null, _playingItem);
                MessageBox.Show(this, "Não foi possível consultar as legendas desta mídia.",
                    "XenaTV · Legendas", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ContextMenuStrip menu = new ContextMenuStrip();
            int current = LibVlcPlayer.CurrentSubtitleTrack();
            ToolStripMenuItem disabled = new ToolStripMenuItem("Desativadas") { Checked = current < 0 };
            disabled.Click += delegate {
                if (!LibVlcPlayer.SetSubtitleTrack(-1))
                    MessageBox.Show(this, "Não foi possível desativar as legendas.",
                        "XenaTV · Legendas", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            menu.Items.Add(disabled);
            if (tracks.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("Nenhuma legenda disponível nesta mídia") { Enabled = false });
            foreach (LibVlcTrackOption track in tracks)
            {
                LibVlcTrackOption selected = track;
                ToolStripMenuItem option = new ToolStripMenuItem(track.Name) { Checked = track.Id == current };
                option.Click += delegate {
                    if (!LibVlcPlayer.SetSubtitleTrack(selected.Id))
                        MessageBox.Show(this, "O LibVLC não conseguiu ativar esta legenda.",
                            "XenaTV · Legendas", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                };
                menu.Items.Add(option);
            }
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        private void ShowSources()
        {
            if (_state.Sources.Count == 0) { MessageBox.Show(this, "Nenhuma fonte importada.", "XenaTV · Fontes"); return; }
            StringBuilder text = new StringBuilder();
            foreach (Source source in _state.Sources)
            {
                int count = _state.Items.Count(i => i.SourceId == source.Id);
                text.Append("• ").Append(source.Name).Append(" — ").Append(source.Kind).Append(" — ").Append(count).AppendLine(" itens");
            }
            MessageBox.Show(this, text.ToString(), "XenaTV · Fontes");
        }

        private static string DisplayType(string type)
        {
            if (type == "Live") return "TV ao vivo";
            if (type == "Movie") return "Filme";
            if (type == "Series") return "Série";
            if (type == "Episode") return "Episódio";
            return "Revisar tipo";
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_liveImmersiveMode && e.KeyCode == Keys.Escape)
            {
                ExitLiveGuideToHome();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.F11)
            {
                ToggleFullScreen();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if ((e.KeyCode == Keys.Left || e.KeyCode == Keys.Right) && _playingItem != null &&
                !(_search.Focused || _category.Focused || _grid.ContainsFocus || _volumeBar.Focused || _seekBar.Focused || ActiveControl is TextBoxBase))
            {
                SeekBySeconds(e.KeyCode == Keys.Left ? -10 : 10);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Escape && !String.IsNullOrEmpty(_search.Text))
            {
                _search.Clear(); e.Handled = true;
            }
            base.OnKeyDown(e);
        }
    }

    internal sealed class M3uUrlDialog : Form
    {
        private readonly TextBox _name = new TextBox();
        private readonly TextBox _address = new TextBox();
        private readonly TextBox _agent = new TextBox();
        private readonly TextBox _referer = new TextBox();
        private readonly TextBox _epgAddress = new TextBox();
        public string SourceName { get { return _name.Text.Trim(); } }
        public string Address { get { return _address.Text.Trim(); } }
        public string UserAgent { get { return _agent.Text.Trim(); } }
        public string Referer { get { return _referer.Text.Trim(); } }
        public string EpgAddress { get { return _epgAddress.Text.Trim(); } }

        public M3uUrlDialog()
        {
            Text = "Adicionar playlist M3U por endereço"; Width = 620; Height = 390; StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(18, 16, 26); ForeColor = Color.White; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            TableLayoutPanel layout = DialogHelpers.DialogLayout(this, 5);
            DialogHelpers.AddField(layout, "Nome da fonte", _name);
            DialogHelpers.AddField(layout, "Endereço M3U", _address);
            DialogHelpers.AddField(layout, "XMLTV / EPG URL (opcional)", _epgAddress);
            DialogHelpers.AddField(layout, "User-Agent (opcional)", _agent);
            DialogHelpers.AddField(layout, "Referer (opcional)", _referer);
            DialogHelpers.AddButtons(layout);
        }
    }

    internal sealed class XtreamDialog : Form
    {
        private readonly TextBox _name = new TextBox();
        private readonly TextBox _address = new TextBox();
        private readonly TextBox _user = new TextBox();
        private readonly TextBox _secret = new TextBox();
        private readonly TextBox _agent = new TextBox();
        private readonly TextBox _referer = new TextBox();
        private readonly TextBox _epgAddress = new TextBox();
        public string SourceName { get { return _name.Text.Trim(); } }
        public string Address { get { return _address.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Secret { get { return _secret.Text; } }
        public string UserAgent { get { return _agent.Text.Trim(); } }
        public string Referer { get { return _referer.Text.Trim(); } }
        public string EpgAddress { get { return _epgAddress.Text.Trim(); } }

        public XtreamDialog()
        {
            Text = "Adicionar Xtream Codes"; Width = 620; Height = 490; StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(18, 16, 26); ForeColor = Color.White; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            _secret.PasswordChar = '●';
            TableLayoutPanel layout = DialogHelpers.DialogLayout(this, 7);
            DialogHelpers.AddField(layout, "Nome da fonte", _name);
            DialogHelpers.AddField(layout, "Servidor/base (ex.: https://host:porta)", _address);
            DialogHelpers.AddField(layout, "Usuário", _user);
            DialogHelpers.AddField(layout, "Senha", _secret);
            DialogHelpers.AddField(layout, "XMLTV / EPG URL (opcional)", _epgAddress);
            DialogHelpers.AddField(layout, "User-Agent (opcional)", _agent);
            DialogHelpers.AddField(layout, "Referer (opcional)", _referer);
            DialogHelpers.AddButtons(layout);
        }
    }

    internal static class DialogHelpers
    {
        public static TableLayoutPanel DialogLayout(Form form, int fieldCount)
        {
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 2, RowCount = fieldCount + 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < fieldCount; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50)); form.Controls.Add(layout); return layout;
        }
        public static void AddField(TableLayoutPanel layout, string label, TextBox input)
        {
            Label caption = new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(218, 210, 232) };
            input.Dock = DockStyle.Fill; input.Margin = new Padding(4, 7, 4, 7); input.BackColor = Color.FromArgb(31, 27, 40); input.ForeColor = Color.White; input.BorderStyle = BorderStyle.FixedSingle;
            layout.Controls.Add(caption); layout.Controls.Add(input);
        }
        public static void AddButtons(TableLayoutPanel layout)
        {
            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            Button cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Width = 100, Height = 34 };
            Button save = new Button { Text = "Importar", DialogResult = DialogResult.OK, Width = 100, Height = 34, BackColor = Color.FromArgb(89, 60, 128), ForeColor = Color.White };
            buttons.Controls.Add(cancel); buttons.Controls.Add(save); layout.Controls.Add(new Label()); layout.Controls.Add(buttons);
            Form form = layout.Parent as Form;
            if (form != null) { form.AcceptButton = save; form.CancelButton = cancel; }
        }
    }

    internal static class TextBoxExtensions
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int message, IntPtr wParam, string lParam);

        public static void PlaceholderTextCompat(this TextBox box, string text)
        {
            box.AccessibleDescription = text;
            box.HandleCreated += delegate { SendMessage(box.Handle, 0x1501, new IntPtr(1), text); };
        }
    }

    internal static class SelfTest
    {
        public static int Run()
        {
            int failures = 0;
            AppState incompleteState = new AppState { Sources = null, Items = null };
            incompleteState.Normalize();
            Check(incompleteState.Sources != null && incompleteState.Items != null &&
                incompleteState.Sources.Count == 0 && incompleteState.Items.Count == 0,
                "normalização do estado local inicializa coleções ausentes", ref failures);
            AppState nullableState = new AppState {
                Sources = new List<Source> { null, new Source { Id = "valid-source" } },
                Items = new List<CatalogItem> { null, new CatalogItem { Id = "valid-item" } }
            };
            nullableState.Normalize();
            Check(nullableState.Sources.Count == 1 && nullableState.Items.Count == 1,
                "normalização remove registros nulos do catálogo restaurado", ref failures);
            AppState guideDefaults = new AppState { FavoriteItemKeys = null, RecentItemKeys = null };
            guideDefaults.Normalize();
            Check(guideDefaults.FavoriteItemKeys != null && guideDefaults.RecentItemKeys != null,
                "preferências do guia inteligente inicializam em catálogos antigos", ref failures);
            Source source = new Source { Id = "source-fixture", Kind = "M3U_FILE", Address = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", "synthetic-library.m3u")), Name = "Fixture local" };
            try
            {
                string m3u = File.ReadAllText(source.Address, Encoding.UTF8);
                List<CatalogItem> items = CatalogImport.ParseM3u(m3u, source);
                Check(items.Count == 4, "M3U fixture: 3 mídias e 1 pasta de série", ref failures);
                Check(items.Any(i => i.Type == "Live"), "classificação de TV ao vivo", ref failures);
                Check(items.Any(i => i.Type == "Movie"), "classificação de filme", ref failures);
                CatalogItem m3uSeries = items.FirstOrDefault(i => i.Type == "Series");
                CatalogItem m3uEpisode = items.FirstOrDefault(i => i.Type == "Episode");
                Check(m3uSeries != null && m3uEpisode != null && m3uEpisode.ParentId == m3uSeries.ProviderId,
                    "M3U agrupa episódios em uma pasta de série navegável", ref failures);
                Check(CatalogView.Filter(items, "Series", "", "", CancellationToken.None).Count == 1,
                    "área Séries mostra pastas, não episódios soltos duplicados", ref failures);
                Check(CatalogView.Filter(items, "Series", "", "", CancellationToken.None, source.Id, m3uSeries == null ? "" : m3uSeries.ProviderId).Count == 1,
                    "pasta M3U abre os episódios associados", ref failures);
                string multiSeriesM3u =
                    "#EXTM3U\n" +
                    "#EXTINF:-1 group-title=\"Series\",Série Alfa S01E01 Piloto\nhttps://example.test/series/alfa/1\n" +
                    "#EXTINF:-1 group-title=\"Series\",Série Alfa S01E02 Segundo episódio\nhttps://example.test/series/alfa/2\n" +
                    "#EXTINF:-1 group-title=\"Series\",Série Beta S01E01 Estreia\nhttps://example.test/series/beta/1\n";
                List<CatalogItem> multiSeriesItems = CatalogImport.ParseM3u(multiSeriesM3u,
                    new Source { Id = "multi-series", Kind = "M3U_URL", Address = "https://example.test/list.m3u" });
                List<CatalogItem> multiSeriesFolders = multiSeriesItems.Where(i => i.Type == "Series").ToList();
                CatalogItem alphaFolder = multiSeriesFolders.FirstOrDefault(folder => folder.Name == "Série Alfa");
                Check(multiSeriesFolders.Count == 2 && alphaFolder != null &&
                    multiSeriesItems.Count(i => i.Type == "Episode" && i.ParentId == alphaFolder.ProviderId) == 2,
                    "M3U agrupa várias temporadas/episódios por série sem misturar títulos", ref failures);
                List<CatalogItem> categoryNamedSeries = CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"The Office\",S01E01 Pilot\nhttps://example.test/series/office/1",
                    new Source { Id = "category-series", Kind = "M3U_URL", Address = "https://example.test/list.m3u" });
                Check(categoryNamedSeries.Any(i => i.Type == "Series" && i.Name == "The Office") &&
                    categoryNamedSeries.Any(i => i.Type == "Episode" && !String.IsNullOrEmpty(i.ParentId)),
                    "M3U usa o grupo como nome quando o episódio começa pelo código da temporada", ref failures);
                int reportedProgress = -1;
                List<CatalogItem> progressItems = CatalogImport.ParseM3u(m3u, source, CancellationToken.None, count => reportedProgress = count);
                Check(progressItems.Count == 4 && reportedProgress == 4, "parser M3U informa mídias e pastas no progresso final", ref failures);
                bool importCancellationObserved = false;
                using (CancellationTokenSource cancelledImport = new CancellationTokenSource())
                {
                    cancelledImport.Cancel();
                    try { CatalogImport.ParseM3u(m3u, source, cancelledImport.Token, null); }
                    catch (OperationCanceledException) { importCancellationObserved = true; }
                }
                Check(importCancellationObserved, "parser M3U interrompe imediatamente quando cancelado", ref failures);
                Check(items.Select(i => i.Id).Distinct().Count() == items.Count, "identidade sem colisão nesta fixture", ref failures);
                Check(CatalogImport.VerifyLimitedReadStreamContract(),
                    "stream limitado respeita leitura zero, limite e descarte do stream interno", ref failures);
                bool oversizedM3uLineRejected = false;
                try
                {
                    string oversizedLine = "#EXTINF:-1," + new string('X', 1024 * 1024 + 1);
                    CatalogImport.ParseM3u(oversizedLine, new Source { Id = "oversized-line", Kind = "M3U_URL", Address = "https://example.test/list.m3u" });
                }
                catch (InvalidDataException) { oversizedM3uLineRejected = true; }
                Check(oversizedM3uLineRejected, "parser M3U limita linhas individuais a 1 MiB", ref failures);
                List<CatalogItem> crlfItems = CatalogImport.ParseM3u(
                    "#EXTM3U\r\n#EXTINF:-1 group-title=\"Filmes\",CRLF\r\nhttps://example.test/movie/crlf.mp4\r\n",
                    new Source { Id = "crlf-fixture", Kind = "M3U_URL", Address = "https://example.test/list.m3u" });
                Check(crlfItems.Count == 1 && crlfItems[0].Name == "CRLF", "parser M3U preserva linhas Windows CRLF", ref failures);
                List<CatalogItem> quotedCommaItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 tvg-name=\"Título, Original\" group-title=\"Filmes, Drama\",Nome exibido\nhttps://example.test/movie/quoted/1.mp4",
                    new Source { Id = "quoted-comma", Kind = "M3U_URL", Address = "https://example.test/list.m3u" });
                Check(quotedCommaItems.Count == 1 && quotedCommaItems[0].Name == "Nome exibido" &&
                    quotedCommaItems[0].Category == "Filmes, Drama",
                    "M3U encontra separador EXTINF fora de atributos entre aspas", ref failures);
                Check(items.Where(i => i.Type != "Series").All(i => i.Url.Contains("xenatv-poc.wav")), "resolução de caminho local relativo para mídias, sem URL fictícia na pasta", ref failures);
                Source remoteM3u = new Source { Id = "remote-fixture", Kind = "M3U_URL", Address = "https://example.test/playlists/library.m3u?token=fixture-token" };
                Source epgHeaderSource = new Source { Id = "epg-header", Kind = "M3U_URL", Address = "https://example.test/playlists/live/list.m3u" };
                CatalogImport.ParseM3u("#EXTM3U url-tvg=\"../guide.xml\"\n#EXTINF:-1 tvg-id=\"news.id\" group-title=\"News\",News\nhttps://example.test/live/news",
                    epgHeaderSource);
                Check(epgHeaderSource.EpgAddress == "https://example.test/playlists/guide.xml",
                    "M3U detecta e resolve URL XMLTV relativa declarada no cabeçalho", ref failures);
                DateTime epgNow = DateTime.UtcNow;
                string epgStart = epgNow.AddMinutes(-10).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
                string epgStop = epgNow.AddMinutes(30).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
                string epgNextStart = epgNow.AddMinutes(35).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
                string epgNextStop = epgNow.AddMinutes(90).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
                string xmlTvFixture = "<tv>" +
                    "<programme channel=\"news.id\" start=\"" + epgStart + "\" stop=\"" + epgStop + "\">" +
                    "<title lang=\"en\">English fallback</title><title lang=\"pt\">Jornal da Noite</title><desc>Resumo do dia</desc></programme>" +
                    "<programme channel=\"news.id\" start=\"" + epgNextStart + "\" stop=\"" + epgNextStop + "\">" +
                    "<title lang=\"pt\">Previsão do Tempo</title></programme></tv>";
                Dictionary<string, List<EpgProgram>> parsedEpg = EpgCatalog.Parse(new StringReader(xmlTvFixture), CancellationToken.None);
                Check(parsedEpg.ContainsKey("news.id") && parsedEpg["news.id"].Count == 2 &&
                    parsedEpg["news.id"][0].Title == "Jornal da Noite" &&
                    parsedEpg["news.id"][0].Description == "Resumo do dia",
                    "parser XMLTV associa canais, prioriza título em português e lê descrição", ref failures);
                string xmlTvWithDeclaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + xmlTvFixture;
                using (MemoryStream epgBytes = new MemoryStream(Encoding.UTF8.GetBytes(xmlTvWithDeclaration)))
                {
                    Dictionary<string, List<EpgProgram>> parsedEpgStream = EpgCatalog.Parse(epgBytes, CancellationToken.None);
                    Check(parsedEpgStream.ContainsKey("news.id") && parsedEpgStream["news.id"][0].Title == "Jornal da Noite",
                        "parser XMLTV respeita a codificação declarada no fluxo", ref failures);
                }
                bool epgDtdRejected = false;
                try
                {
                    EpgCatalog.Parse(new StringReader("<!DOCTYPE tv [<!ENTITY xxe SYSTEM=\"file:///windows/win.ini\">]><tv><programme channel=\"x\"><title>&xxe;</title></programme></tv>"),
                        CancellationToken.None);
                }
                catch (XmlException) { epgDtdRejected = true; }
                Check(epgDtdRejected, "parser XMLTV bloqueia DTD e entidades externas", ref failures);
                bool epgCancellationObserved = false;
                using (CancellationTokenSource epgCancelled = new CancellationTokenSource())
                {
                    epgCancelled.Cancel();
                    try { EpgCatalog.Parse(new StringReader(xmlTvFixture), epgCancelled.Token); }
                    catch (OperationCanceledException) { epgCancellationObserved = true; }
                }
                Check(epgCancellationObserved, "parser XMLTV respeita cancelamento", ref failures);
                StringBuilder progressPlaylist = new StringBuilder("#EXTM3U\n");
                for (int i = 0; i < 5001; i++)
                    progressPlaylist.Append("#EXTINF:-1 group-title=\"Filmes\",Filme ").Append(i)
                        .Append("\nhttps://example.test/movie/user/pass/").Append(i).Append(".mp4\n");
                List<int> progressMarks = new List<int>();
                List<CatalogItem> progressCatalog = CatalogImport.ParseM3u(progressPlaylist.ToString(), remoteM3u,
                    CancellationToken.None, count => progressMarks.Add(count));
                Check(progressCatalog.Count == 5001 && progressMarks.Contains(5000) && progressMarks.Last() == 5001,
                    "importação M3U informa progresso em lotes e contagem final", ref failures);
                bool midImportCancellationObserved = false;
                using (CancellationTokenSource cancelAtBatch = new CancellationTokenSource())
                {
                    try
                    {
                        CatalogImport.ParseM3u(progressPlaylist.ToString(), remoteM3u, cancelAtBatch.Token,
                            count => { if (count >= 5000) cancelAtBatch.Cancel(); });
                    }
                    catch (OperationCanceledException) { midImportCancellationObserved = true; }
                }
                Check(midImportCancellationObserved, "importação M3U interrompe após cancelamento durante parsing", ref failures);
                List<CatalogItem> remoteItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Canais\",Canal Remoto\n../streams/live.m3u8?token=fixture-token", remoteM3u);
                Check(remoteItems.Count == 1 && remoteItems[0].Url == "https://example.test/streams/live.m3u8?token=fixture-token",
                    "M3U remoto resolve entrada relativa no host da playlist", ref failures);
                Source redirectedM3u = CatalogImport.ForM3uResponse(remoteM3u,
                    new Uri("https://cdn.example.test/path/sub/library.m3u"));
                List<CatalogItem> redirectedItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Canais\",Canal após redirecionamento\n../streams/live.m3u8",
                    redirectedM3u);
                Check(redirectedM3u.Address == "https://cdn.example.test/path/sub/library.m3u" &&
                    redirectedItems.Count == 1 && redirectedItems[0].Url == "https://cdn.example.test/path/streams/live.m3u8",
                    "M3U remoto resolve caminhos relativos usando a URL final após redirecionamento", ref failures);
                List<CatalogItem> routedItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n" +
                    "#EXTINF:-1 group-title=\"Conteúdo\",Filme sem extensão\nhttps://example.test/movie/u/p/101\n" +
                    "#EXTINF:-1 group-title=\"Drama\",Nome da série S01E02\nhttps://example.test/series/u/p/202\n" +
                    "#EXTINF:-1 group-title=\"Canais\",Canal sem extensão\nhttps://example.test/live/u/p/303",
                    remoteM3u);
                Check(routedItems.Count == 4 && routedItems[0].Type == "Movie" &&
                    routedItems[1].Type == "Episode" && routedItems[2].Type == "Live" &&
                    routedItems.Any(i => i.Type == "Series" && i.Name == "Nome da série"),
                    "M3U identifica VOD, séries e canais por rota e cria a pasta de série", ref failures);
                List<CatalogItem> cultureItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n" +
                    "#EXTINF:-1 group-title=\"Animes\",Anime sem padrão S/E\nhttps://example.test/catalog/item/501\n" +
                    "#EXTINF:-1 group-title=\"Doramas\",Dorama sem extensão\nhttps://example.test/catalog/item/502\n" +
                    "#EXTINF:-1 group-title=\"Novelas\",Novela sem extensão\nhttps://example.test/catalog/item/503",
                    remoteM3u);
                Check(cultureItems.Count == 3 && cultureItems.All(i => i.Type == "Episode"),
                    "M3U reconhece grupos Animes, Doramas e Novelas como séries", ref failures);
                Check(ThrowsInvalidData(() => CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Canais\",Entrada Local\nfile:///C:/Windows/win.ini", remoteM3u)),
                    "M3U remoto rejeita esquema file://", ref failures);
                Check(ThrowsInvalidData(() => CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Canais\",Esquema Incorreto\njavascript:alert(1)", remoteM3u)),
                    "M3U remoto rejeita esquema não HTTP", ref failures);
                Check(ThrowsInvalidData(() => CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Canais\",Caminho fora da origem\n..\\outside.wav", source)),
                    "M3U local rejeita caminho que sai da pasta da playlist", ref failures);
                string userSelectedMedia = Path.Combine(Path.GetTempPath(), "xenatv-local-fixture.wav");
                List<CatalogItem> absoluteLocalItems = CatalogImport.ParseM3u(
                    "#EXTM3U\n#EXTINF:-1 group-title=\"Filmes\",Mídia local selecionada\n" + userSelectedMedia, source);
                Check(absoluteLocalItems.Count == 1 && absoluteLocalItems[0].Url == Path.GetFullPath(userSelectedMedia),
                    "M3U local conserva caminhos absolutos escolhidos pelo usuário", ref failures);
                SourceIdentityTests(ref failures);
                Source headerSource = new Source { UserAgent = "XenaTV-fixture-agent", Referer = "https://example.test/allowed" };
                HttpWebRequest headerRequest = CatalogImport.CreateRequest("https://example.test/player_api.php", headerSource);
                Check(headerRequest.UserAgent == "XenaTV-fixture-agent" && headerRequest.Referer == "https://example.test/allowed",
                    "requisições Xtream aplicam User-Agent e Referer da fonte", ref failures);
                Check(CatalogImport.IsTls12Enabled(),
                    "requisições HTTPS habilitam TLS 1.2 no .NET Framework", ref failures);
                string sanitized = AppDiagnostics.Sanitize(
                    "https://provider.test/live/fixture-user/fixture-password/33.ts?username=fixture-user&password=fixture-password&token=fixture-token",
                    new Source { Address = "https://provider.test", UserName = "fixture-user", Secret = "fixture-password" }, null);
                Check(!sanitized.Contains("fixture-user") && !sanitized.Contains("fixture-password") && !sanitized.Contains("fixture-token"),
                    "redação remove usuário, senha e token de URLs", ref failures);
                string fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", "xtream");
                Source xtream = new Source { Id = "xtream-fixture", Kind = "XTREAM", Address = "http://127.0.0.1:4178/player_api.php", UserName = "fixture-only", Secret = "not-a-secret", UserAgent = "XenaTV-fixture-agent", Referer = "https://example.test/xtream" };
                List<CatalogItem> apiItems = CatalogImport.ParseXtreamFixture(
                    File.ReadAllText(Path.Combine(fixtures, "live.json")),
                    File.ReadAllText(Path.Combine(fixtures, "live-categories.json")),
                    File.ReadAllText(Path.Combine(fixtures, "vod.json")),
                    File.ReadAllText(Path.Combine(fixtures, "vod-categories.json")),
                    File.ReadAllText(Path.Combine(fixtures, "series.json")),
                    File.ReadAllText(Path.Combine(fixtures, "series-categories.json")), xtream);
                Check(apiItems.Count == 3, "fixtures Xtream: live, VOD e série", ref failures);
                Check(apiItems.Any(i => i.Type == "Live") && apiItems.Any(i => i.Type == "Movie") && apiItems.Any(i => i.Type == "Series"),
                    "classificação Xtream preserva os três tipos", ref failures);
                Check(apiItems.All(i => i.UserAgent == xtream.UserAgent && i.Referer == xtream.Referer),
                    "mídias Xtream preservam User-Agent e Referer para playback", ref failures);
                Check(apiItems.First(i => i.Type == "Live").TvgId == "news.id",
                    "Xtream preserva epg_channel_id para associar programação XMLTV", ref failures);
                Check(apiItems.First(i => i.Type == "Series").Url == "", "série não é tratada como URL reproduzível", ref failures);
                List<CatalogItem> episodes = CatalogImport.ParseEpisodesFixture(File.ReadAllText(Path.Combine(fixtures, "episodes.json")), xtream, "series-301", "Série de Teste");
                Check(episodes.Count == 1 && episodes[0].Type == "Episode" && episodes[0].Season == 1,
                    "fixture Xtream mantém episódio e temporada separados", ref failures);
                Check(episodes.Count == 1 && episodes[0].UserAgent == xtream.UserAgent && episodes[0].Referer == xtream.Referer,
                    "episódios Xtream preservam User-Agent e Referer", ref failures);
                Check(ThrowsInvalidData(() => CatalogImport.ParseEpisodesFixture(
                    "{\"episodes\":{\"1\":[{\"id\":9,\"direct_source\":\"file:///C:/Windows/win.ini\"}]}}", xtream, "series-9", "Série")),
                    "Xtream rejeita direct_source com esquema local", ref failures);
                Source specialCredentials = new Source { Address = "https://example.test:8443/prefix/player_api.php", UserName = "user@name", Secret = "p/ass?&" };
                string streamPath = CatalogImport.BuildStreamUri(specialCredentials, "live", "17", "ts");
                Check(streamPath.IndexOf("user%40name", StringComparison.OrdinalIgnoreCase) >= 0, "URL Xtream codifica usuário em segmento separado", ref failures);
                Check(streamPath.IndexOf("p%2Fass%3F%26", StringComparison.OrdinalIgnoreCase) >= 0,
                    "URL Xtream codifica senha em segmento separado", ref failures);
                AppState episodeState = new AppState {
                    Sources = new List<Source> { xtream, new Source { Id = "other-source", Kind = "XTREAM" } },
                    FavoriteItemKeys = new List<string> { "saved-favorite" },
                    RecentItemKeys = new List<string> { "saved-recent" },
                    Items = new List<CatalogItem> {
                        new CatalogItem { SourceId = xtream.Id, ParentId = "series-301", ProviderId = "episode-old-a", Type = "Episode" },
                        new CatalogItem { SourceId = "other-source", ParentId = "series-301", ProviderId = "episode-b", Type = "Episode" }
                    }
                };
                AppState mergedEpisodes = CatalogMerge.ReplaceEpisodes(episodeState, xtream.Id, "series-301", episodes);
                Check(mergedEpisodes.Items.Count == 2 && mergedEpisodes.Items.Any(i => i.SourceId == "other-source" && i.ProviderId == "episode-b") &&
                    mergedEpisodes.Items.Any(i => i.SourceId == xtream.Id && i.ProviderId == "401"),
                    "substituição de episódios mantém outra fonte com o mesmo series_id", ref failures);
                Check(mergedEpisodes.FavoriteItemKeys.Contains("saved-favorite") && mergedEpisodes.RecentItemKeys.Contains("saved-recent"),
                    "carregamento de episódios preserva favoritos e recentes", ref failures);
                CatalogItem uncertain = new CatalogItem { Id = "same-id", SourceId = "source-a", Name = "Item ambíguo", Type = "Unknown", Url = "https://example.test/item/1", Category = "Diversos", UserAgent = "agent", Referer = "referer" };
                CatalogItem otherSource = new CatalogItem { Id = "same-id", SourceId = "source-b", Name = "Outro item", Type = "Unknown", Url = "https://example.test/item/1" };
                AppState classificationState = new AppState {
                    Sources = new List<Source> { new Source { Id = "source-a" }, new Source { Id = "source-b" } },
                    FavoriteItemKeys = new List<string> { "saved-favorite" },
                    RecentItemKeys = new List<string> { "saved-recent" },
                    Items = new List<CatalogItem> { uncertain, otherSource }
                };
                AppState classified = CatalogReclassification.ChangeType(classificationState, uncertain, "Movie");
                Check(classified.Items[0].Type == "Movie" && classified.Items[1].Type == "Unknown",
                    "reclassificação altera somente o item selecionado, sem misturar fontes", ref failures);
                Check(classificationState.Items[0].Type == "Unknown" && classified.Items[0].Url == uncertain.Url &&
                    classified.Items[0].UserAgent == uncertain.UserAgent && classified.Items[0].Referer == uncertain.Referer,
                    "reclassificação é transacional e preserva URL e cabeçalhos", ref failures);
                Check(classified.FavoriteItemKeys.Contains("saved-favorite") && classified.RecentItemKeys.Contains("saved-recent"),
                    "reclassificação preserva favoritos e recentes do guia", ref failures);
                bool invalidClassificationRejected = false;
                try { CatalogReclassification.ChangeType(classificationState, uncertain, "Series"); }
                catch (InvalidOperationException) { invalidClassificationRejected = true; }
                Check(invalidClassificationRejected, "reclassificação rejeita tipos não suportados", ref failures);
                List<CatalogItem> viewItems = new List<CatalogItem> {
                    new CatalogItem { Name = "Canal 1", Type = "Live", Category = "Esportes" },
                    new CatalogItem { Name = "Filme 1", Type = "Movie", Category = "Ação" },
                    new CatalogItem { Name = "Série 1", Type = "Series", Category = "Drama", SourceId = "source-a", ProviderId = "series-a" },
                    new CatalogItem { Name = "Episódio 1", Type = "Episode", Category = "Drama", SourceId = "source-a", ParentId = "series-a" },
                    new CatalogItem { Name = "Episódio de outra fonte", Type = "Episode", Category = "Drama", SourceId = "source-b", ParentId = "series-a" },
                    new CatalogItem { Name = "Episódio de outra série", Type = "Episode", Category = "Comédia", SourceId = "source-a", ParentId = "series-b" }
                };
                Check(CatalogView.Filter(viewItems, "Series", "", "", CancellationToken.None).Count == 1,
                    "filtro de Séries mostra pastas e episódios sem agrupamento", ref failures);
                Check(CatalogView.Filter(viewItems, "Series", "", "", CancellationToken.None, "source-a", "series-a").Count == 1,
                    "diretório de série filtra por fonte e identificador pai", ref failures);
                Check(CatalogView.Categories(viewItems, "Series", CancellationToken.None, "source-a", "series-a").SequenceEqual(new[] { "Drama" }),
                    "categorias do diretório usam somente episódios da série aberta", ref failures);
                Check(CatalogView.Filter(viewItems, "Movie", "Ação", "filme", CancellationToken.None).Count == 1,
                    "busca e categoria combinam sem misturar tipos", ref failures);
                List<CatalogItem> legacyTypeItems = new List<CatalogItem> {
                    new CatalogItem { Name = "Filme legado", Type = "FILMES", Category = "Ação" },
                    new CatalogItem { Name = "Série legada", Type = "séries", Category = "Drama" },
                    new CatalogItem { Name = "Episódio legado", Type = "episódios", Category = "Drama" },
                    new CatalogItem { Name = "Canal legado", Type = "CANAIS", Category = "Esportes" }
                };
                Check(CatalogView.Filter(legacyTypeItems, "Movie", "", "", CancellationToken.None).Count == 1,
                    "filtro de Filmes reconhece tipos legados/localizados", ref failures);
                Check(CatalogView.Filter(legacyTypeItems, "Series", "", "", CancellationToken.None).Count == 2,
                    "filtro de Séries reconhece pastas e episódios legados/localizados", ref failures);
                Check(CatalogView.Categories(legacyTypeItems, "Movie", CancellationToken.None).SequenceEqual(new[] { "Ação" }) &&
                    CatalogView.Categories(legacyTypeItems, "Series", CancellationToken.None).SequenceEqual(new[] { "Drama" }),
                    "categorias acompanham tipos legados/localizados", ref failures);
                Check(CatalogView.Categories(viewItems, "Series", CancellationToken.None).SequenceEqual(new[] { "Drama" }),
                    "categorias de Séries correspondem às pastas de primeiro nível", ref failures);
                Check(CatalogView.ResolveCategory(new[] { "Ação", "Drama" }, "Esportes") == "",
                    "troca de seção limpa categoria que não existe na nova área", ref failures);
                Check(CatalogView.ResolveCategory(new[] { "AÇÃO", "Drama" }, "Ação") == "AÇÃO",
                    "troca de seção preserva a categoria usando o nome canônico", ref failures);
                Check(CatalogView.ResolveCategory(new[] { "Ação", "Drama" }, "drama") == "Drama",
                    "troca de seção conserva categoria válida sem diferenciar maiúsculas", ref failures);
                CatalogItem guideOne = new CatalogItem { Id = "channel-1", SourceId = "src-a", Name = "Canal Notícias", Type = "Live", Category = "Notícias", Url = "https://example.test/live/1" };
                CatalogItem guideTwo = new CatalogItem { Id = "channel-2", SourceId = "src-a", Name = "Canal Esportes", Type = "Live", Category = "Esportes", Url = "https://example.test/live/2" };
                AppState guideState = new AppState();
                ChannelGuideRules.ToggleFavorite(guideState, guideOne);
                ChannelGuideRules.RememberRecent(guideState, guideTwo);
                ChannelGuideRules.RememberRecent(guideState, guideOne);
                Check(ChannelGuideRules.IsFavorite(guideState, guideOne) &&
                    ChannelGuideRules.Filter(new[] { guideOne, guideTwo }, guideState, "Favoritos", "").Count == 1,
                    "guia inteligente filtra e persiste favoritos por fonte/canal", ref failures);
                Check(ChannelGuideRules.Filter(new[] { guideOne, guideTwo }, guideState, "Recentes", "").FirstOrDefault() == guideOne,
                    "guia inteligente ordena canais recentes pelo último acesso", ref failures);
                List<KeyValuePair<string, int>> guideCounts = ChannelGuideRules.CategoryCounts(new[] { guideOne, guideTwo }, guideState);
                Check(guideCounts.Any(pair => pair.Key == "Todos" && pair.Value == 2) &&
                    guideCounts.Any(pair => pair.Key == "Recentes" && pair.Value == 2) &&
                    guideCounts.Any(pair => pair.Key == "Favoritos" && pair.Value == 1) &&
                    guideCounts.Any(pair => pair.Key == "Notícias" && pair.Value == 1),
                    "guia inteligente conta Todos, Recentes, Favoritos e grupos reais", ref failures);
                ChannelGuideRules.ToggleFavorite(guideState, guideOne);
                Check(!ChannelGuideRules.IsFavorite(guideState, guideOne),
                    "guia inteligente remove favorito sem alterar item do catálogo", ref failures);
                bool cancellationObserved = false;
                using (CancellationTokenSource cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try { CatalogView.Filter(viewItems, "All", "", "", cancelled.Token); }
                    catch (OperationCanceledException) { cancellationObserved = true; }
                }
                Check(cancellationObserved, "filtro obedece cancelamento de busca obsoleta", ref failures);
                bool guideFilterCancellationObserved = false;
                using (CancellationTokenSource guideCancelled = new CancellationTokenSource())
                {
                    guideCancelled.Cancel();
                    try { ChannelGuideRules.Filter(new[] { guideOne, guideTwo }, guideState, "Todos", "", guideCancelled.Token); }
                    catch (OperationCanceledException) { guideFilterCancellationObserved = true; }
                }
                Check(guideFilterCancellationObserved, "guia inteligente interrompe filtros obsoletos", ref failures);
                bool guideCategoryCancellationObserved = false;
                using (CancellationTokenSource guideCategoryCancelled = new CancellationTokenSource())
                {
                    guideCategoryCancelled.Cancel();
                    try { ChannelGuideRules.CategoryCounts(new[] { guideOne, guideTwo }, guideState, guideCategoryCancelled.Token); }
                    catch (OperationCanceledException) { guideCategoryCancellationObserved = true; }
                }
                Check(guideCategoryCancellationObserved, "contagem de categorias do guia respeita cancelamento", ref failures);
                bool episodeCancellationObserved = false;
                using (CancellationTokenSource episodeCancelled = new CancellationTokenSource())
                {
                    episodeCancelled.Cancel();
                    try
                    {
                        CatalogImport.LoadEpisodes(
                            new Source { Id = "cancel-source", Kind = "XTREAM", Address = "https://example.test", UserName = "test", Secret = "test" },
                            "series-1", "Série de teste", episodeCancelled.Token);
                    }
                    catch (OperationCanceledException) { episodeCancellationObserved = true; }
                }
                Check(episodeCancellationObserved, "carregamento de episódios respeita cancelamento antes da rede", ref failures);
                Check(LibVlcPlayer.PauseCommandForState(3) == 1, "controle do player pausa somente quando está reproduzindo", ref failures);
                Check(LibVlcPlayer.PauseCommandForState(4) == 0, "controle do player retoma quando está pausado", ref failures);
                Check(LibVlcPlayer.PauseCommandForState(1) == -1 && LibVlcPlayer.PauseCommandForState(7) == -1,
                    "controle do player ignora estados de abertura e erro", ref failures);
                Check(MainForm.TimeToSeekValue(0, 100000) == 0 &&
                    MainForm.TimeToSeekValue(50000, 100000) == 500 &&
                    MainForm.TimeToSeekValue(150000, 100000) == 1000,
                    "barra de reprodução converte posição para escala de 0 a 1000 com limites", ref failures);
                Check(MainForm.SeekTimeForValue(0, 100000) == 0 &&
                    MainForm.SeekTimeForValue(500, 100000) == 50000 &&
                    MainForm.SeekTimeForValue(1000, 100000) == 100000 &&
                    MainForm.SeekTimeForValue(1500, 100000) == 100000,
                    "barra de reprodução converte escala para tempo e limita valores", ref failures);
                Check(MainForm.SeekTimeForValue(500, 0) == 0 && MainForm.TimeToSeekValue(100, 0) == 0,
                    "barra de reprodução trata duração desconhecida sem divisão por zero", ref failures);
                Check(MainForm.NeedsResumeRestore(0, 60000) &&
                    MainForm.NeedsResumeRestore(10000, 60000) &&
                    !MainForm.NeedsResumeRestore(58000, 60000) &&
                    !MainForm.NeedsResumeRestore(20000, 12000),
                    "retomada distingue checkpoint distante de posição já restaurada", ref failures);
                CatalogItem featureMovie = new CatalogItem { Id = "feature-movie", SourceId = "feature-source", Name = "Filme em destaque", Type = "Movie" };
                CatalogItem featureEpisode = new CatalogItem { Id = "feature-episode", SourceId = "feature-source", Name = "Episódio recente", Type = "Episode" };
                CatalogItem featureSeries = new CatalogItem { Id = "feature-series", SourceId = "feature-source", Name = "Pasta de série", Type = "Series" };
                Dictionary<string, PlaybackProgressEntry> featureProgress = new Dictionary<string, PlaybackProgressEntry>(StringComparer.Ordinal);
                featureProgress[ChannelGuideRules.Key(featureMovie)] = new PlaybackProgressEntry { UpdatedUtcTicks = 10 };
                featureProgress[ChannelGuideRules.Key(featureEpisode)] = new PlaybackProgressEntry { UpdatedUtcTicks = 20 };
                Check(MainForm.SelectFeaturedItem(new[] { featureMovie, featureEpisode, featureSeries }, null, featureProgress) == featureEpisode,
                    "destaque da Home prioriza o título assistido mais recentemente", ref failures);
                Check(MainForm.SelectFeaturedItem(new[] { featureMovie, featureEpisode, featureSeries }, featureMovie, featureProgress) == featureMovie,
                    "destaque da Home prioriza o título que está em reprodução", ref failures);
                CatalogItem latestEpisode = new CatalogItem { Id = "ep-new", Type = "Episode", Season = 2, Episode = 3, Name = "S02E03" };
                CatalogItem olderEpisode = new CatalogItem { Id = "ep-old", Type = "Episode", Season = 1, Episode = 9, Name = "S01E09" };
                CatalogItem middleEpisode = new CatalogItem { Id = "ep-mid", Type = "Episode", Season = 2, Episode = 2, Name = "S02E02" };
                List<CatalogItem> latestEpisodes = MainForm.SelectLatestEpisodes(new[] { olderEpisode, middleEpisode, latestEpisode, featureMovie });
                Check(latestEpisodes.Count == 3 && latestEpisodes[0] == latestEpisode && latestEpisodes[1] == middleEpisode,
                    "novos episódios da Home priorizam temporada e episódio mais recentes", ref failures);
                AppState testState = new AppState();
                testState.Sources.Add(new Source {
                    Id = "fake", Name = "Fonte fictícia", Secret = "senha-falsa",
                    EpgAddress = "https://example.test/xmltv.php"
                });
                testState.Items.AddRange(items);
                testState.FavoriteItemKeys.Add("fake|favorite|fixture");
                testState.RecentItemKeys.Add("fake|recent|fixture");
                string temp = Path.Combine(Path.GetTempPath(), "xenatv-selftest-" + Guid.NewGuid().ToString("N") + ".dpapi");
                SaveRoundTrip(temp, testState, ref failures);
                AppStoreChunkTests(ref failures);
                Console.WriteLine(failures == 0 ? "SELFTEST: PASS" : "SELFTEST: FAIL (" + failures + ")");
                return failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine("SELFTEST: ERROR " + ex.GetType().Name);
                return 1;
            }
        }

        private static void SaveRoundTrip(string path, AppState state, ref int failures)
        {
            try
            {
                byte[] clear = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(state));
                byte[] protectedBytes = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(path, protectedBytes);
                byte[] restored = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                AppState value = new JavaScriptSerializer().Deserialize<AppState>(Encoding.UTF8.GetString(restored));
                Check(value.Sources.Count == 1 && value.Sources[0].Secret == "senha-falsa", "DPAPI CurrentUser round-trip sintético", ref failures);
                Check(value.Sources[0].EpgAddress == "https://example.test/xmltv.php",
                    "configuração XMLTV da fonte persiste no armazenamento local", ref failures);
                Check(value.FavoriteItemKeys.Contains("fake|favorite|fixture") &&
                    value.RecentItemKeys.Contains("fake|recent|fixture"),
                    "DPAPI legado conserva preferências do guia inteligente", ref failures);
                Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("senha-falsa"), "segredo fictício não legível no arquivo DPAPI", ref failures);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        private static void WriteProtectedTestJson(BinaryWriter writer, string json)
        {
            byte[] clear = Encoding.UTF8.GetBytes(json ?? "");
            byte[] protectedBytes = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
            writer.Write(protectedBytes.Length);
            writer.Write(protectedBytes);
        }

        private static void AppStoreChunkTests(ref int failures)
        {
            string path = Path.Combine(Path.GetTempPath(), "xenatv-chunked-" + Guid.NewGuid().ToString("N") + ".dpapi");
            try
            {
                List<CatalogItem> chunkItems = new List<CatalogItem>();
                for (int i = 0; i < 5001; i++)
                    chunkItems.Add(new CatalogItem {
                        Id = "chunk-" + i, SourceId = "chunk-source", Name = "Item " + i,
                        Type = i % 2 == 0 ? "Movie" : "Episode",
                        Url = "https://example.test/" + i + (i == 0 ? "?token=chunk-secret" : "")
                    });
                AppState original = new AppState {
                    Sources = new List<Source> { new Source { Id = "chunk-source", Name = "Fixture", Secret = "chunk-secret" } },
                    Items = chunkItems,
                    FavoriteItemKeys = new List<string> { "chunk-source|favorite|https://example.test/favorite" },
                    RecentItemKeys = new List<string> { "chunk-source|recent|https://example.test/recent" }
                };
                AppStore.SaveToPath(path, original);
                AppState restored = AppStore.LoadFromPath(path);
                Check(restored.Sources.Count == 1 && restored.Sources[0].Secret == "chunk-secret" &&
                    restored.Items.Count == 5001 && restored.Items[0].Id == "chunk-0" && restored.Items[5000].Id == "chunk-5000",
                    "armazenamento DPAPI em blocos preserva dados entre dois blocos", ref failures);
                Check(restored.FavoriteItemKeys.SequenceEqual(original.FavoriteItemKeys) &&
                    restored.RecentItemKeys.SequenceEqual(original.RecentItemKeys),
                    "armazenamento DPAPI preserva favoritos e canais recentes do guia", ref failures);
                Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("chunk-secret"),
                    "armazenamento em blocos não expõe segredos em texto", ref failures);

                string v2Path = Path.Combine(Path.GetTempPath(), "xenatv-chunked-v2-" + Guid.NewGuid().ToString("N") + ".dpapi");
                try
                {
                    AppState v2State = new AppState {
                        Sources = new List<Source> { new Source { Id = "v2-source", Name = "Formato antigo" } },
                        Items = new List<CatalogItem> { new CatalogItem { Id = "v2-item", SourceId = "v2-source", Name = "V2", Type = "Live" } }
                    };
                    using (FileStream stream = new FileStream(v2Path, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
                    {
                        writer.Write(Encoding.ASCII.GetBytes("XENATV02"));
                        writer.Write(2);
                        WriteProtectedTestJson(writer, new JavaScriptSerializer().Serialize(v2State.Sources));
                        writer.Write(v2State.Items.Count);
                        writer.Write(1);
                        writer.Write(1);
                        WriteProtectedTestJson(writer, new JavaScriptSerializer().Serialize(v2State.Items));
                    }
                    AppState v2Restored = AppStore.LoadFromPath(v2Path);
                    v2Restored.Normalize();
                    Check(v2Restored.Items.Count == 1 && v2Restored.Items[0].Id == "v2-item" &&
                        v2Restored.FavoriteItemKeys.Count == 0 && v2Restored.RecentItemKeys.Count == 0,
                        "armazenamento em blocos v2 continua compatível com catálogos anteriores", ref failures);
                }
                finally { try { if (File.Exists(v2Path)) File.Delete(v2Path); } catch { } }

                byte[] legacyClear = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(original));
                File.WriteAllBytes(path, ProtectedData.Protect(legacyClear, null, DataProtectionScope.CurrentUser));
                AppState legacy = AppStore.LoadFromPath(path);
                Check(legacy.Sources.Count == 1 && legacy.Items.Count == 5001 && legacy.Items[5000].Id == "chunk-5000",
                    "armazenamento DPAPI legado continua compatível", ref failures);
            }
            catch (Exception ex)
            {
                Check(false, "armazenamento em blocos: " + ex.GetType().Name, ref failures);
            }
            finally
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                try { if (File.Exists(path + ".new")) File.Delete(path + ".new"); } catch { }
            }
        }

        private static void SourceIdentityTests(ref int failures)
        {
            Source accountOne = new Source { Kind = "XTREAM", Address = "https://Host.test:443/prefix/player_api.php", UserName = "account-one", Secret = "old-password" };
            Source accountTwo = new Source { Kind = "XTREAM", Address = "https://host.test:443/prefix/get.php", UserName = "account-two", Secret = "other-password" };
            Source rotatedPassword = new Source { Kind = "XTREAM", Address = "https://host.test:443/prefix", UserName = "account-one", Secret = "new-password" };
            Check(!SourceIdentity.Same(accountOne, accountTwo), "Xtream distingue contas no mesmo servidor", ref failures);
            Check(SourceIdentity.Same(accountOne, rotatedPassword), "Xtream conserva identidade ao rotacionar a senha", ref failures);
        }

        private static bool ThrowsInvalidData(Action action)
        {
            try { action(); return false; }
            catch (InvalidDataException) { return true; }
        }

        private static void Check(bool ok, string name, ref int failures)
        {
            string result = (ok ? "PASS " : "FAIL ") + name;
            Console.WriteLine(result);
            if (!ok) failures++;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Any(a => a == "--self-test")) return SelfTest.Run();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.Run(new MainForm()); return 0; }
            catch (Exception ex)
            {
                MessageBox.Show("O XenaTV não conseguiu carregar os dados locais. O arquivo protegido foi mantido. Detalhe: " + ex.GetType().Name,
                    "XenaTV · Inicialização", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}