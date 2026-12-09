using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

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

    public sealed class AppState
    {
        public List<Source> Sources { get; set; }
        public List<CatalogItem> Items { get; set; }
        public AppState()
        {
            Sources = new List<Source>();
            Items = new List<CatalogItem>();
        }
    }

    internal static class AppStore
    {
        private static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenaTV", "Windows");
        private static readonly string StatePath = Path.Combine(Root, "state.dpapi");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 100 };

        public static AppState Load()
        {
            if (!File.Exists(StatePath)) return new AppState();
            try
            {
                byte[] protectedBytes = File.ReadAllBytes(StatePath);
                byte[] clear = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                AppState value = Json.Deserialize<AppState>(Encoding.UTF8.GetString(clear));
                return value ?? new AppState();
            }
            catch
            {
                throw new InvalidDataException("O armazenamento local não pôde ser aberto pela conta atual. O arquivo foi preservado.");
            }
        }

        public static void Save(AppState state)
        {
            Directory.CreateDirectory(Root);
            byte[] clear = Encoding.UTF8.GetBytes(Json.Serialize(state));
            byte[] protectedBytes = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
            string temporary = StatePath + ".new";
            File.WriteAllBytes(temporary, protectedBytes);
            if (File.Exists(StatePath)) File.Replace(temporary, StatePath, null);
            else File.Move(temporary, StatePath);
        }
    }

    internal static class CatalogImport
    {
        private const int MaxItems = 250000;
        private const int MaxResponseBytes = 100 * 1024 * 1024;
        private static readonly Regex Attribute = new Regex(@"([\w-]+)=""([^""]*)""", RegexOptions.Compiled);
        private static readonly Regex EpisodePattern = new Regex(@"(?:^|[^A-Z0-9])S(\d{1,2})E(\d{1,3})(?:[^0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<CatalogItem> Import(Source source)
        {
            if (source.Kind == "M3U_FILE")
            {
                string text = File.ReadAllText(source.Address, Encoding.UTF8);
                return ParseM3u(text, source);
            }
            if (source.Kind == "M3U_URL")
            {
                string text = GetText(source.Address, source);
                return ParseM3u(text, source);
            }
            if (source.Kind == "XTREAM") return ImportXtream(source);
            throw new InvalidOperationException("Tipo de fonte não suportado.");
        }

        public static List<CatalogItem> ParseM3u(string text, Source source)
        {
            List<CatalogItem> items = new List<CatalogItem>();
            string name = null, group = "", tvgId = "", logo = "", userAgent = source.UserAgent, referer = source.Referer;
            string baseDirectory = source.Kind == "M3U_FILE" ? Path.GetDirectoryName(Path.GetFullPath(source.Address)) : null;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = line.IndexOf(',');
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
                    string uri = ResolveMediaAddress(line, baseDirectory);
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
                    if (items.Count > MaxItems) throw new InvalidDataException("A playlist excede o limite seguro de 250.000 itens.");
                }
            }
            return items;
        }

        private static string InferM3uType(string group, string name, string uri)
        {
            string text = (group + " " + name).ToLowerInvariant();
            Match episode = EpisodePattern.Match(name);
            if (episode.Success || HasAny(text, "série", "series", "temporada", "episódio", "episode", "season"))
                return "Episode";
            if (HasAny(text, "filme", "filmes", "movie", "movies", "vod", "cinema")) return "Movie";
            if (HasAny(text, "ao vivo", "live", "canais", "channel", "tv", "esporte", "news")) return "Live";
            string extension = "";
            try { extension = Path.GetExtension(new Uri(uri).AbsolutePath).ToLowerInvariant(); } catch { }
            if (extension == ".m3u8" || extension == ".ts" || extension == ".m2ts") return "Live";
            if (extension == ".mp4" || extension == ".mkv" || extension == ".avi" || extension == ".mov" || extension == ".webm" || extension == ".m4v") return "Movie";
            return "Unknown";
        }

        private static bool HasAny(string text, params string[] words)
        {
            foreach (string word in words) if (text.Contains(word)) return true;
            return false;
        }

        private static string ResolveMediaAddress(string value, string baseDirectory)
        {
            Uri uri;
            if (Uri.TryCreate(value, UriKind.Absolute, out uri)) return uri.IsFile ? uri.LocalPath : uri.ToString();
            if (baseDirectory != null) return Path.GetFullPath(Path.Combine(baseDirectory, value));
            return value;
        }

        private static List<CatalogItem> ImportXtream(Source source)
        {
            object auth = GetJson(BuildApiUri(source, null));
            IDictionary<string, object> root = AsDictionary(auth);
            IDictionary<string, object> userInfo = AsDictionary(Get(root, "user_info"));
            object authFlag = Get(userInfo, "auth");
            if (authFlag != null && Convert.ToString(authFlag) == "0") throw new InvalidOperationException("Autenticação recusada.");

            IDictionary<string, string> liveCategories = CategoryMap(GetJson(BuildApiUri(source, "get_live_categories")));
            IDictionary<string, string> vodCategories = CategoryMap(GetJson(BuildApiUri(source, "get_vod_categories")));
            IDictionary<string, string> seriesCategories = CategoryMap(GetJson(BuildApiUri(source, "get_series_categories")));
            List<CatalogItem> result = new List<CatalogItem>();
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_live_streams")), liveCategories, "Live", "live");
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_vod_streams")), vodCategories, "Movie", "movie");
            AppendXtreamRows(result, source, GetJson(BuildApiUri(source, "get_series")), seriesCategories, "Series", "series");
            if (result.Count > MaxItems) throw new InvalidDataException("O catálogo excede o limite seguro de 250.000 itens.");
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
            return ParseEpisodes(Json().DeserializeObject(json), source, seriesId, seriesName);
        }

        public static List<CatalogItem> LoadEpisodes(Source source, string seriesId, string seriesName)
        {
            return ParseEpisodes(GetJson(BuildApiUri(source, "get_series_info", "series_id=" + Uri.EscapeDataString(seriesId))), source, seriesId, seriesName);
        }

        private static List<CatalogItem> ParseEpisodes(object response, Source source, string seriesId, string seriesName)
        {
            IDictionary<string, object> root = AsDictionary(response);
            IDictionary<string, object> info = AsDictionary(Get(root, "info"));
            string category = Value(Get(info, "category_name"), "Séries");
            IDictionary<string, object> seasons = AsDictionary(Get(root, "episodes"));
            List<CatalogItem> result = new List<CatalogItem>();
            foreach (KeyValuePair<string, object> season in seasons)
            {
                int seasonNumber;
                Int32.TryParse(season.Key, out seasonNumber);
                foreach (object row in Rows(season.Value))
                {
                    IDictionary<string, object> data = AsDictionary(row);
                    string id = Value(Get(data, "id"), "");
                    string episodeName = Value(Get(data, "title"), "Episódio " + Value(Get(data, "episode_num"), ""));
                    string ext = Value(Get(data, "container_extension"), "ts");
                    string episodeNumberText = Value(Get(data, "episode_num"), "0");
                    int episodeNumber; Int32.TryParse(episodeNumberText, out episodeNumber);
                    string direct = Value(Get(data, "direct_source"), "");
                    string url = !String.IsNullOrWhiteSpace(direct) ? direct : BuildStreamUri(source, "series", id, ext).ToString();
                    result.Add(new CatalogItem {
                        Id = Hash(source.Id + "|episode|" + id), SourceId = source.Id,
                        Name = seriesName + " · T" + seasonNumber.ToString("00") + "E" + episodeNumber.ToString("00") + " · " + episodeName,
                        Type = "Episode", Category = category, Url = url, ProviderId = id, ParentId = seriesId,
                        Season = seasonNumber, Episode = episodeNumber, UserAgent = source.UserAgent
                    });
                }
            }
            return result;
        }

        private static void AppendXtreamRows(List<CatalogItem> output, Source source, object payload, IDictionary<string, string> categories, string type, string path)
        {
            foreach (object row in Rows(payload))
            {
                IDictionary<string, object> data = AsDictionary(row);
                string providerId = Value(Get(data, type == "Series" ? "series_id" : "stream_id"), "");
                if (String.IsNullOrWhiteSpace(providerId)) continue;
                string name = Value(Get(data, "name"), type + " " + providerId);
                string categoryId = Value(Get(data, "category_id"), "");
                string category;
                if (!categories.TryGetValue(categoryId, out category)) category = "Sem categoria";
                string ext = Value(Get(data, "container_extension"), type == "Live" ? "ts" : "mp4");
                string url = type == "Series" ? "" : BuildStreamUri(source, path, providerId, ext).ToString();
                string logo = Value(Get(data, type == "Series" ? "cover" : "stream_icon"), "");
                output.Add(new CatalogItem {
                    Id = Hash(source.Id + "|" + type + "|" + providerId), SourceId = source.Id,
                    Name = name, Type = type, Category = category, Url = url, Logo = logo,
                    ProviderId = providerId, UserAgent = source.UserAgent
                });
                if (output.Count > MaxItems) throw new InvalidDataException("O catálogo excede o limite seguro de 250.000 itens.");
            }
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

        private static Uri BuildStreamUri(Source source, string kind, string id, string extension)
        {
            Uri root = ApiRoot(source);
            string path = root.AbsolutePath.TrimEnd('/') + "/" + kind + "/" +
                Uri.EscapeDataString(source.UserName ?? "") + "/" +
                Uri.EscapeDataString(source.Secret ?? "") + "/" +
                Uri.EscapeDataString(id) + "." + Uri.EscapeDataString(extension);
            return new UriBuilder(root) { Path = path, Query = "", Fragment = "" }.Uri;
        }

        private static Uri ApiRoot(Source source)
        {
            Uri input = new Uri(source.Address);
            string path = input.AbsolutePath;
            if (path.EndsWith("/player_api.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "player_api.php".Length);
            else if (path.EndsWith("/get.php", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - "get.php".Length);
            if (!path.EndsWith("/", StringComparison.Ordinal)) path += "/";
            return new UriBuilder(input) { Path = path, Query = "", Fragment = "" }.Uri;
        }

        private static string GetText(string url, Source source)
        {
            HttpWebRequest request = CreateRequest(url, source);
            using (WebResponse response = request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (MemoryStream buffer = ReadLimited(stream, MaxResponseBytes))
            using (StreamReader reader = new StreamReader(new MemoryStream(buffer.ToArray()), Encoding.UTF8, true))
                return reader.ReadToEnd();
        }

        private static object GetJson(Uri url)
        {
            HttpWebRequest request = CreateRequest(url.ToString(), null);
            using (WebResponse response = request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (MemoryStream buffer = ReadLimited(stream, MaxResponseBytes))
                return Json().DeserializeObject(Encoding.UTF8.GetString(buffer.ToArray()));
        }

        private static HttpWebRequest CreateRequest(string url, Source source)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            request.UserAgent = !String.IsNullOrWhiteSpace(source == null ? null : source.UserAgent)
                ? source.UserAgent : "XenaTV-Windows/0.1";
            if (source != null && !String.IsNullOrWhiteSpace(source.Referer)) request.Referer = source.Referer;
            return request;
        }

        private static MemoryStream ReadLimited(Stream input, int maxBytes)
        {
            MemoryStream output = new MemoryStream();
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

    internal static class LibVlcPlayer
    {
        private static IntPtr _instance;
        private static IntPtr _player;
        private static IntPtr _media;
        private static string _vlcDirectory;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);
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
        private static extern void libvlc_media_player_pause(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void libvlc_media_player_stop(IntPtr player);
        [DllImport("libvlc.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int libvlc_media_player_get_state(IntPtr player);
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

        public static void Initialize(IntPtr hwnd)
        {
            if (_player != IntPtr.Zero) { libvlc_media_player_set_hwnd(_player, hwnd); return; }
            _vlcDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC");
            string library = Path.Combine(_vlcDirectory, "libvlc.dll");
            if (!File.Exists(library)) throw new FileNotFoundException("VLC de 64 bits não encontrado em Program Files.", library);
            SetDllDirectory(_vlcDirectory);
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", Path.Combine(_vlcDirectory, "plugins"));
            if (LoadLibrary(library) == IntPtr.Zero) throw new InvalidOperationException("Não foi possível carregar o runtime LibVLC instalado.");
            string plugin = "--plugin-path=" + Path.Combine(_vlcDirectory, "plugins");
            IntPtr arg = Utf8(plugin);
            IntPtr argv = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(argv, arg);
            try { _instance = libvlc_new(1, argv); }
            finally { Marshal.FreeHGlobal(argv); Marshal.FreeHGlobal(arg); }
            if (_instance == IntPtr.Zero) throw new InvalidOperationException("LibVLC não inicializou.");
            _player = libvlc_media_player_new(_instance);
            if (_player == IntPtr.Zero) throw new InvalidOperationException("LibVLC não criou o player.");
            libvlc_media_player_set_hwnd(_player, hwnd);
        }

        public static void Play(CatalogItem item, IntPtr hwnd)
        {
            Initialize(hwnd);
            Stop();
            Uri fileUri;
            bool isFile = !Uri.TryCreate(item.Url, UriKind.Absolute, out fileUri) || fileUri.IsFile;
            IntPtr source = Utf8(isFile
                ? (fileUri != null && fileUri.IsFile ? fileUri.LocalPath : item.Url)
                : item.Url);
            try { _media = isFile ? libvlc_media_new_path(_instance, source) : libvlc_media_new_location(_instance, source); }
            finally { Marshal.FreeHGlobal(source); }
            if (_media == IntPtr.Zero) throw new InvalidOperationException("LibVLC não abriu a fonte selecionada.");
            if (!String.IsNullOrWhiteSpace(item.UserAgent))
                AddOption(":http-user-agent=" + item.UserAgent);
            if (!String.IsNullOrWhiteSpace(item.Referer))
                AddOption(":http-referrer=" + item.Referer);
            AddOption(":network-caching=1500");
            libvlc_media_player_set_media(_player, _media);
            if (libvlc_media_player_play(_player) != 0) throw new InvalidOperationException("LibVLC recusou iniciar a mídia.");
        }

        private static void AddOption(string value)
        {
            IntPtr text = Utf8(value);
            try { libvlc_media_add_option(_media, text); }
            finally { Marshal.FreeHGlobal(text); }
        }

        public static void Pause()
        {
            if (_player != IntPtr.Zero) libvlc_media_player_pause(_player);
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

    internal sealed class MainForm : Form
    {
        private AppState _state;
        private readonly DataGridView _grid = new DataGridView();
        private readonly TextBox _search = new TextBox();
        private readonly ComboBox _category = new ComboBox();
        private readonly Label _sectionTitle = new Label();
        private readonly Label _status = new Label();
        private readonly Label _playerStatus = new Label();
        private readonly Panel _video = new Panel();
        private readonly Timer _filterTimer = new Timer();
        private readonly Timer _playerTimer = new Timer();
        private readonly List<Button> _importButtons = new List<Button>();
        private List<CatalogItem> _visible = new List<CatalogItem>();
        private string _section = "Live";
        private bool _updatingCategories;

        public MainForm()
        {
            Text = "XenaTV · Windows 0.1";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1000, 700);
            Size = new Size(1440, 900);
            BackColor = Color.FromArgb(9, 8, 18);
            ForeColor = Color.FromArgb(245, 241, 250);
            Font = new Font("Segoe UI", 10F);
            KeyPreview = true;
            _state = AppStore.Load();
            BuildLayout();
            _filterTimer.Interval = 250;
            _filterTimer.Tick += delegate { _filterTimer.Stop(); RefreshCatalogAsync(); };
            _playerTimer.Interval = 500;
            _playerTimer.Tick += delegate { UpdatePlayerState(); };
            _playerTimer.Start();
        }

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = BackColor };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);

            Panel header = new Panel { Dock = DockStyle.Fill, Padding = new Padding(22, 13, 22, 10) };
            header.Paint += delegate(object sender, PaintEventArgs e) {
                using (LinearGradientBrush brush = new LinearGradientBrush(header.ClientRectangle,
                    Color.FromArgb(42, 27, 70), Color.FromArgb(14, 28, 30), 0F))
                    e.Graphics.FillRectangle(brush, header.ClientRectangle);
                using (Pen pen = new Pen(Color.FromArgb(72, 75, 70, 104))) e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
            };
            Label brand = new Label { Text = "XenaTV", AutoSize = true, Font = new Font("Segoe UI Semibold", 26F, FontStyle.Bold), ForeColor = Color.FromArgb(220, 193, 255), Location = new Point(22, 10) };
            Label subtitle = new Label { Text = "SUA CENTRAL DE ENTRETENIMENTO", AutoSize = true, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), ForeColor = Color.FromArgb(134, 211, 175), Location = new Point(190, 33) };
            header.Controls.Add(brand); header.Controls.Add(subtitle);
            root.Controls.Add(header, 0, 0);

            TableLayoutPanel body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = BackColor };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(body, 0, 1);

            Panel sidebar = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(15, 13, 23), Padding = new Padding(14, 22, 12, 12) };
            FlowLayoutPanel nav = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, Height = 350 };
            AddNav(nav, "TV AO VIVO", "Live");
            AddNav(nav, "FILMES", "Movie");
            AddNav(nav, "SÉRIES", "Series");
            AddNav(nav, "TODOS OS ITENS", "All");
            Button sources = StyledButton("FONTES E LISTAS", false);
            sources.Width = 188; sources.Click += delegate { ShowSources(); };
            nav.Controls.Add(sources);
            sidebar.Controls.Add(nav);
            Label sidebarNote = new Label { Dock = DockStyle.Bottom, Height = 58, Text = "Importações protegidas na conta atual do Windows.", ForeColor = Color.FromArgb(143, 135, 159), Font = new Font("Segoe UI", 8.5F) };
            sidebar.Controls.Add(sidebarNote);
            body.Controls.Add(sidebar, 0, 0);

            TableLayoutPanel content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(20, 16, 20, 16) };
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 51));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 49));
            body.Controls.Add(content, 1, 0);

            FlowLayoutPanel toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 8, 0, 6) };
            _sectionTitle.Text = "TV AO VIVO"; _sectionTitle.Width = 160; _sectionTitle.Height = 38; _sectionTitle.TextAlign = ContentAlignment.MiddleLeft;
            _sectionTitle.Font = new Font("Segoe UI Semibold", 16F, FontStyle.Bold); _sectionTitle.ForeColor = Color.FromArgb(235, 229, 245);
            _search.Width = 230; _search.Height = 36; _search.Font = Font; _search.BackColor = Color.FromArgb(22, 19, 31); _search.ForeColor = ForeColor; _search.BorderStyle = BorderStyle.FixedSingle; _search.PlaceholderTextCompat("Pesquisar catálogo...");
            _search.TextChanged += delegate { _filterTimer.Stop(); _filterTimer.Start(); };
            _category.Width = 150; _category.DropDownStyle = ComboBoxStyle.DropDownList; _category.BackColor = Color.FromArgb(22, 19, 31); _category.ForeColor = ForeColor; _category.Items.Add("Todas as categorias"); _category.SelectedIndex = 0; _category.SelectedIndexChanged += delegate { if (!_updatingCategories) RefreshCatalogAsync(); };
            Button addFile = StyledButton("+ M3U ARQUIVO", false); addFile.Width = 125; addFile.Click += async delegate { await AddM3uFileAsync(); }; _importButtons.Add(addFile);
            Button addUrl = StyledButton("+ M3U URL", false); addUrl.Width = 105; addUrl.Click += async delegate { await AddM3uUrlAsync(); }; _importButtons.Add(addUrl);
            Button addXtream = StyledButton("+ XTREAM", true); addXtream.Width = 105; addXtream.Click += async delegate { await AddXtreamAsync(); }; _importButtons.Add(addXtream);
            toolbar.Controls.Add(_sectionTitle); toolbar.Controls.Add(_search); toolbar.Controls.Add(_category); toolbar.Controls.Add(addFile); toolbar.Controls.Add(addUrl); toolbar.Controls.Add(addXtream);
            content.Controls.Add(toolbar, 0, 0);

            _grid.Dock = DockStyle.Fill; _grid.BackgroundColor = Color.FromArgb(14, 12, 21); _grid.BorderStyle = BorderStyle.None;
            _grid.AllowUserToAddRows = false; _grid.AllowUserToDeleteRows = false; _grid.ReadOnly = true; _grid.MultiSelect = false;
            _grid.RowHeadersVisible = false; _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.EnableHeadersVisualStyles = false; _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(29, 24, 41);
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(214, 204, 229);
            _grid.DefaultCellStyle.BackColor = Color.FromArgb(14, 12, 21); _grid.DefaultCellStyle.ForeColor = Color.FromArgb(235, 231, 241);
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(67, 48, 98); _grid.DefaultCellStyle.SelectionForeColor = Color.White;
            _grid.GridColor = Color.FromArgb(39, 34, 51); _grid.RowTemplate.Height = 36; _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "CONTEÚDO", FillWeight = 46 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "CATEGORIA", FillWeight = 24 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "TIPO", FillWeight = 14 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "FONTE", FillWeight = 20 });
            _grid.VirtualMode = true; _grid.CellValueNeeded += GridCellValueNeeded;
            _grid.CellDoubleClick += async delegate { await PlayOrOpenSeriesAsync(); };
            _grid.KeyDown += async delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.Handled = true; await PlayOrOpenSeriesAsync(); } };
            content.Controls.Add(_grid, 0, 1);

            TableLayoutPanel player = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.FromArgb(5, 5, 8), Margin = new Padding(0, 12, 0, 0) };
            player.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); player.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); player.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            _video.Dock = DockStyle.Fill; _video.BackColor = Color.Black;
            player.Controls.Add(_video, 0, 0);
            FlowLayoutPanel controls = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 16, 25), Padding = new Padding(8, 6, 8, 5), WrapContents = false };
            Button play = StyledButton("▶ / ⏸", false); play.Width = 95; play.Click += delegate { LibVlcPlayer.Pause(); };
            Button stop = StyledButton("PARAR", false); stop.Width = 82; stop.Click += delegate { LibVlcPlayer.Stop(); _playerStatus.Text = "Reprodução parada"; };
            _playerStatus.AutoSize = false; _playerStatus.Width = 450; _playerStatus.Height = 31; _playerStatus.TextAlign = ContentAlignment.MiddleLeft; _playerStatus.ForeColor = Color.FromArgb(183, 174, 198);
            controls.Controls.Add(play); controls.Controls.Add(stop); controls.Controls.Add(_playerStatus);
            player.Controls.Add(controls, 0, 1);
            _status.Dock = DockStyle.Fill; _status.ForeColor = Color.FromArgb(151, 143, 167);
            player.Controls.Add(_status, 0, 2);
            content.Controls.Add(player, 0, 2);
            Load += delegate {
                try { LibVlcPlayer.Initialize(_video.Handle); _playerStatus.Text = "LibVLC nativo disponível"; }
                catch { _playerStatus.Text = "Player indisponível: instale VLC 64 bits para habilitar reprodução."; }
                RefreshCatalogAsync();
            };
            FormClosing += delegate { _filterTimer.Stop(); _playerTimer.Stop(); LibVlcPlayer.Dispose(); };
        }

        private void AddNav(FlowLayoutPanel nav, string caption, string key)
        {
            Button button = StyledButton(caption, key == "Live");
            button.Width = 188; button.Click += delegate { _section = key; _sectionTitle.Text = caption; RefreshCatalogAsync(); };
            nav.Controls.Add(button);
        }

        private Button StyledButton(string text, bool primary)
        {
            Button button = new Button { Text = text, Height = 40, Margin = new Padding(2, 2, 2, 8), FlatStyle = FlatStyle.Flat, ForeColor = Color.FromArgb(242, 238, 249), BackColor = primary ? Color.FromArgb(79, 53, 117) : Color.FromArgb(29, 25, 39), Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold), Cursor = Cursors.Hand };
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(132, 92, 184) : Color.FromArgb(57, 49, 70);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(55, 42, 75);
            return button;
        }

        private void GridCellValueNeeded(object sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _visible.Count) return;
            CatalogItem item = _visible[e.RowIndex];
            if (e.ColumnIndex == 0) e.Value = item.Name;
            else if (e.ColumnIndex == 1) e.Value = item.Category;
            else if (e.ColumnIndex == 2) e.Value = DisplayType(item.Type);
            else { Source source = _state.Sources.FirstOrDefault(s => s.Id == item.SourceId); e.Value = source == null ? "" : source.Name; }
        }

        private void RefreshCatalogAsync()
        {
            if (IsDisposed) return;
            string query = _search.Text.Trim();
            string category = _category.SelectedIndex <= 0 ? "" : Convert.ToString(_category.SelectedItem);
            List<CatalogItem> snapshot = _state.Items.ToList();
            Task.Run(() => snapshot.Where(item =>
                (_section == "All" || item.Type == _section || (_section == "Series" && item.Type == "Episode")) &&
                (category.Length == 0 || item.Category == category) &&
                (query.Length == 0 || item.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || item.Category.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            ).ToList()).ContinueWith(task => {
                if (IsDisposed || task.IsFaulted) return;
                _visible = task.Result;
                _grid.RowCount = _visible.Count;
                _grid.Invalidate();
                _status.Text = _visible.Count == 0
                    ? "Sem conteúdo nesta área. Importe uma fonte M3U ou Xtream para começar."
                    : _visible.Count.ToString("N0") + " itens · busca e filtro aplicados localmente";
                RefreshCategories(snapshot);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void RefreshCategories(List<CatalogItem> snapshot)
        {
            string previous = _category.SelectedIndex > 0 ? Convert.ToString(_category.SelectedItem) : "";
            List<string> categories = snapshot.Where(i => _section == "All" || i.Type == _section || (_section == "Series" && i.Type == "Episode"))
                .Select(i => i.Category).Where(c => !String.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c).ToList();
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
                Source source = new Source { Id = Guid.NewGuid().ToString("N"), Kind = "M3U_URL", Name = dialog.SourceName, Address = dialog.Address, UserAgent = dialog.UserAgent, Referer = dialog.Referer };
                await ImportSourceAsync(source);
            }
        }

        private async Task AddXtreamAsync()
        {
            using (XtreamDialog dialog = new XtreamDialog())
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Source source = new Source { Id = Guid.NewGuid().ToString("N"), Kind = "XTREAM", Name = dialog.SourceName, Address = dialog.Address, UserName = dialog.UserName, Secret = dialog.Secret, UserAgent = "XenaTV-Windows/0.1" };
                await ImportSourceAsync(source);
            }
        }

        private async Task ImportSourceAsync(Source incoming)
        {
            SetImportControls(false);
            _status.Text = "Importando em segundo plano… a interface continua disponível.";
            try
            {
                Source prior = _state.Sources.FirstOrDefault(s => s.Kind == incoming.Kind && String.Equals(s.Address, incoming.Address, StringComparison.OrdinalIgnoreCase));
                if (prior != null) incoming.Id = prior.Id;
                List<CatalogItem> imported = await Task.Run(() => CatalogImport.Import(incoming));
                if (imported.Count == 0) throw new InvalidDataException("A fonte não retornou itens importáveis.");
                AppState candidate = new AppState();
                candidate.Sources = _state.Sources.Where(s => s.Id != incoming.Id).ToList();
                candidate.Sources.Add(incoming);
                candidate.Items = _state.Items.Where(i => i.SourceId != incoming.Id).ToList();
                candidate.Items.AddRange(imported);
                await Task.Run(() => AppStore.Save(candidate));
                _state = candidate;
                RefreshCatalogAsync();
                _status.Text = "Importação concluída: " + imported.Count.ToString("N0") + " itens. Catálogo salvo de forma protegida.";
            }
            catch (Exception ex)
            {
                string code = ex is WebException ? "resposta de rede/autenticação" : ex is InvalidDataException ? "formato ou limite da fonte" : "leitura/importação";
                _status.Text = "Importação não concluída (" + code + "). Catálogo anterior preservado.";
                MessageBox.Show(this, "Não foi possível concluir a importação. A lista anterior foi preservada. Verifique o endereço, formato e acessibilidade da fonte.", "XenaTV · Importação", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { SetImportControls(true); }
        }

        private void SetImportControls(bool enabled)
        {
            foreach (Button button in _importButtons) button.Enabled = enabled;
            UseWaitCursor = !enabled;
        }

        private async Task PlayOrOpenSeriesAsync()
        {
            if (_grid.CurrentRow == null || _grid.CurrentRow.Index < 0 || _grid.CurrentRow.Index >= _visible.Count) return;
            CatalogItem item = _visible[_grid.CurrentRow.Index];
            if (item.Type == "Series" && String.IsNullOrWhiteSpace(item.Url))
            {
                Source source = _state.Sources.FirstOrDefault(s => s.Id == item.SourceId);
                if (source == null) return;
                _status.Text = "Carregando episódios da série…";
                try
                {
                    List<CatalogItem> episodes = await Task.Run(() => CatalogImport.LoadEpisodes(source, item.ProviderId, item.Name));
                    AppState candidate = new AppState { Sources = _state.Sources.ToList(), Items = _state.Items.Where(i => i.ParentId != item.ProviderId).Concat(episodes).ToList() };
                    await Task.Run(() => AppStore.Save(candidate));
                    _state = candidate;
                    _section = "Series"; _sectionTitle.Text = "SÉRIES · " + item.Name;
                    _visible = episodes; _grid.RowCount = _visible.Count; _grid.Invalidate();
                    _status.Text = episodes.Count.ToString("N0") + " episódios carregados.";
                }
                catch
                {
                    _status.Text = "Não foi possível carregar episódios; catálogo preservado.";
                    MessageBox.Show(this, "Não foi possível carregar os episódios desta série.", "XenaTV · Séries", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }
            if (String.IsNullOrWhiteSpace(item.Url)) return;
            try
            {
                LibVlcPlayer.Play(item, _video.Handle);
                _playerStatus.Text = "Reproduzindo: " + item.Name;
            }
            catch
            {
                _playerStatus.Text = "Não foi possível iniciar esta mídia.";
                MessageBox.Show(this, "O player não conseguiu abrir a mídia. Verifique o runtime VLC, a URL e a compatibilidade do formato.", "XenaTV · Player", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void UpdatePlayerState()
        {
            if (!LibVlcPlayer.Available) return;
            int state = LibVlcPlayer.State();
            if (state == 6) _playerStatus.Text = "Reprodução concluída.";
            else if (state == 7) _playerStatus.Text = "O player informou falha ao abrir a mídia.";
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
        public string SourceName { get { return _name.Text.Trim(); } }
        public string Address { get { return _address.Text.Trim(); } }
        public string UserAgent { get { return _agent.Text.Trim(); } }
        public string Referer { get { return _referer.Text.Trim(); } }

        public M3uUrlDialog()
        {
            Text = "Adicionar playlist M3U por endereço"; Width = 620; Height = 330; StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(18, 16, 26); ForeColor = Color.White; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            TableLayoutPanel layout = DialogHelpers.DialogLayout(this);
            DialogHelpers.AddField(layout, "Nome da fonte", _name);
            DialogHelpers.AddField(layout, "Endereço M3U", _address);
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
        public string SourceName { get { return _name.Text.Trim(); } }
        public string Address { get { return _address.Text.Trim(); } }
        public string UserName { get { return _user.Text.Trim(); } }
        public string Secret { get { return _secret.Text; } }

        public XtreamDialog()
        {
            Text = "Adicionar Xtream Codes"; Width = 620; Height = 340; StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(18, 16, 26); ForeColor = Color.White; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            _secret.PasswordChar = '●';
            TableLayoutPanel layout = DialogHelpers.DialogLayout(this);
            DialogHelpers.AddField(layout, "Nome da fonte", _name);
            DialogHelpers.AddField(layout, "Servidor/base (ex.: https://host:porta)", _address);
            DialogHelpers.AddField(layout, "Usuário", _user);
            DialogHelpers.AddField(layout, "Senha", _secret);
            DialogHelpers.AddButtons(layout);
        }
    }

    internal static class DialogHelpers
    {
        public static TableLayoutPanel DialogLayout(Form form)
        {
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 2, RowCount = 5 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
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
        public static void PlaceholderTextCompat(this TextBox box, string text)
        {
            box.AccessibleDescription = text;
            box.Text = "";
        }
    }

    internal static class SelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Source source = new Source { Id = "source-fixture", Kind = "M3U_FILE", Address = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", "synthetic-library.m3u")), Name = "Fixture local" };
            try
            {
                string m3u = File.ReadAllText(source.Address, Encoding.UTF8);
                List<CatalogItem> items = CatalogImport.ParseM3u(m3u, source);
                Check(items.Count == 3, "M3U fixture: 3 itens", ref failures);
                Check(items.Any(i => i.Type == "Live"), "classificação de TV ao vivo", ref failures);
                Check(items.Any(i => i.Type == "Movie"), "classificação de filme", ref failures);
                Check(items.Any(i => i.Type == "Episode"), "classificação de episódio", ref failures);
                Check(items.Select(i => i.Id).Distinct().Count() == items.Count, "identidade sem colisão nesta fixture", ref failures);
                Check(items.All(i => i.Url.Contains("xenatv-poc.wav")), "resolução de caminho local relativo", ref failures);
                string fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", "xtream");
                Source xtream = new Source { Id = "xtream-fixture", Kind = "XTREAM", Address = "http://127.0.0.1:4178/player_api.php", UserName = "fixture-only", Secret = "not-a-secret" };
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
                Check(apiItems.First(i => i.Type == "Series").Url == "", "série não é tratada como URL reproduzível", ref failures);
                List<CatalogItem> episodes = CatalogImport.ParseEpisodesFixture(File.ReadAllText(Path.Combine(fixtures, "episodes.json")), xtream, "series-301", "Série de Teste");
                Check(episodes.Count == 1 && episodes[0].Type == "Episode" && episodes[0].Season == 1,
                    "fixture Xtream mantém episódio e temporada separados", ref failures);
                AppState testState = new AppState(); testState.Sources.Add(new Source { Id = "fake", Name = "Fonte fictícia", Secret = "senha-falsa" }); testState.Items.AddRange(items);
                string temp = Path.Combine(Path.GetTempPath(), "xenatv-selftest-" + Guid.NewGuid().ToString("N") + ".dpapi");
                SaveRoundTrip(temp, testState, ref failures);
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
                Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("senha-falsa"), "segredo fictício não legível no arquivo DPAPI", ref failures);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        private static void Check(bool ok, string name, ref int failures)
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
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
