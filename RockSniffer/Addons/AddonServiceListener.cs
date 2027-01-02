using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using RockSniffer.Addons.Storage;
using RockSniffer.Configuration;
using RockSnifferLib.Events;
using RockSnifferLib.Logging;
using RockSnifferLib.RSHelpers;
using RockSnifferLib.Sniffing;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace RockSniffer.Addons
{
    internal class AddonServiceListener
    {
        //Class to easily serialize response data
        [Serializable]
        private class JsonResponse
        {
            public bool success = false;
            [JsonConverter(typeof(StringEnumConverter))]
            public SnifferState currentState = SnifferState.NONE;
            public RSMemoryReadout memoryReadout;
            public SongDetails songDetails;

            public string Version => Program.version;
        }

        private HttpListener listener;
        private IPAddress ip;

        private Thread listenThread;

        private RSMemoryReadout memReadout = new RSMemoryReadout();
        private SongDetails songDetails = new SongDetails();

        private readonly object responseLock = new object();
        private readonly object storageLock = new object();
        private SnifferState currentState = SnifferState.NONE;
        private readonly AddonSettings settings;
        private readonly IAddonStorage storage;

        public AddonServiceListener(IPAddress ip, AddonSettings settings, IAddonStorage storage)
        {
            this.settings = settings;
            this.storage = storage;
            this.ip = ip;

            listener = new HttpListener();
            listener.Prefixes.Add($"http://{ip}:{settings.port}/");
            listener.Start();

            listenThread = new Thread(Listen)
            {
                Name = "Addon Service Listener"
            };
            listenThread.Start();
        }

        internal void OnCurrentSongChanged(object sender, OnSongChangedArgs args)
        {
            lock (responseLock)
                songDetails = args.songDetails;
        }

        internal void OnMemoryReadout(object sender, OnMemoryReadoutArgs args)
        {
            lock (responseLock)
                memReadout = args.memoryReadout.Clone();
        }

        internal void OnStateChanged(object sender, OnStateChangedArgs args)
        {
            lock (responseLock)
                currentState = args.newState;
        }

        private JsonResponse Snapshot()
        {
            lock (responseLock)
            {
                bool matchingSong = songDetails != null && songDetails.IsValid() &&
                    memReadout != null && string.Equals(songDetails.songID, memReadout.songID,
                        StringComparison.OrdinalIgnoreCase);
                return new JsonResponse
                {
                    success = matchingSong,
                    currentState = currentState,
                    memoryReadout = memReadout,
                    songDetails = matchingSong ? songDetails : null
                };
            }
        }

        private void Listen()
        {
            while (true)
            {
                try
                {
                    var context = listener.GetContext();
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            ServeClient(context);
                        }
                        catch (Exception e)
                        {
                            Logger.LogError("Unable to serve AddonService client");
                            Logger.LogException(e);
                        }
                    });
                }
                catch (Exception e)
                {
                    Logger.LogError("Unable to serve AddonService client");
                    Logger.LogException(e);
                }
            }
        }

        private void ServeClient(HttpListenerContext context)
        {
            var request = context.Request;
            using var response = context.Response;

            try
            {
                var method = HttpMethod.Parse(request.HttpMethod);
                var url = request.Url;
                if (url is null)
                {
                    RespondWithCode(response, HttpStatusCode.BadRequest);
                    return;
                }
                
                var host = url.Host;

                // When the Host header does not match our configured listen address
                if (!string.Equals(host, ip.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    // Redirect "localhost" to the configured ip:port address
                    if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                    {
                        response.StatusCode = (int)HttpStatusCode.TemporaryRedirect;
                        response.RedirectLocation = $"http://{ip}:{settings.port}{url.PathAndQuery}";
                        return;
                    }

                    // Host header did not match, and not using localhost
                    RespondWithCode(response, HttpStatusCode.BadRequest);
                    return;
                }
                
                // Handle OPTIONS requests before anything
                if (method == HttpMethod.Options)
                {
                    RespondWithCode(response,  HttpStatusCode.NoContent);
                    return;
                }

                // Only allow GET and PUT requests
                if (method != HttpMethod.Get && method != HttpMethod.Put)
                {
                    response.AddHeader("Allow", "GET, PUT, OPTIONS");
                    RespondWithCode(response, HttpStatusCode.MethodNotAllowed);
                    return;
                }

                var path = url.AbsolutePath;

                if (path.StartsWith("/storage/"))
                {
                    string[] parts = path.Substring("/storage/".Length).TrimEnd('/').Split('/');

                    if (parts.Length != 2)
                    {
                        RespondWithCode(response, HttpStatusCode.BadRequest, "Invalid storage path");
                        return;
                    }

                    string addonId = parts[0];
                    string key = parts[1];

                    if (method == HttpMethod.Get)
                    {
                        try
                        {
                            string storedValue;
                            lock (storageLock)
                                storedValue = storage.GetValue(addonId, key) ?? "null";
                            RespondText(response, storedValue, "text/json");
                        }
                        catch (ArgumentException)
                        {
                            RespondWithCode(response,  HttpStatusCode.BadRequest, "Invalid addon storage id");
                        }
                    }
                    else if (method == HttpMethod.Put)
                    {
                        var value = "";
                        if (request.HasEntityBody)
                        {
                            using var reader = new StreamReader(request.InputStream);
                            value = reader.ReadToEnd();
                        }
                        
                        try
                        {
                            lock (storageLock)
                                storage.SetValue(addonId, key, value);
                            RespondWithCode(response, HttpStatusCode.NoContent);
                        }
                        catch (ArgumentException)
                        {
                            RespondWithCode(response, HttpStatusCode.BadRequest, "Invalid addon storage id");
                        }
                    }
                    else
                    {
                        RespondWithCode(response,  HttpStatusCode.MethodNotAllowed, "Method not allowed");
                    }
                }
                else if (method == HttpMethod.Get && path.StartsWith("/addons"))
                {
                    if (settings.serveAddons)
                    {
                        TryServeAddons(response, path);
                    }
                    else
                    {
                        RespondWithCode(response, HttpStatusCode.InternalServerError, "Addon serving is disabled in config/addons.json");
                    }
                }
                else
                {
                    RespondText(response, JsonConvert.SerializeObject(Snapshot()), "text/json");
                }
            }
            catch (Exception)
            {
                RespondWithCode(response, HttpStatusCode.InternalServerError, "An error occurred while serving this request, refer to the console/log file for more details.");
                throw;
            }
        }

        private void RespondWithCode(HttpListenerResponse response, HttpStatusCode statusCode, string body = "")
        {
            var resp = Encoding.UTF8.GetBytes(body);

            response.StatusCode = (int)statusCode;
            Respond(response, resp, "text/html");
        }

        private void RespondText(HttpListenerResponse response, string text, string contentType)
        {
            var resp = Encoding.UTF8.GetBytes(text);

            Respond(response, resp, contentType);
        }

        private void RespondFile(HttpListenerResponse response, string filePath)
        {
            // Attempt to find a proper mime type for the file, so browsers accept the file in context
            var contentType = Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".htm" or ".html" => "text/html",
                ".css" => "text/css",
                ".js" => "text/javascript",
                
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".svg" => "image/svg+xml",
                ".webp" => "image/webp",
                
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                ".ttf" => "font/ttf",
                ".otf" => "font/otf",
                
                _ => "text/plain"
            };
            
            var fileBytes = File.ReadAllBytes(filePath);

            Respond(response, fileBytes, contentType);
        }

        private void Respond(HttpListenerResponse response, byte[] content, string contentType)
        {
            response.ContentType = contentType;
            response.ContentLength64 = content.Length;
            response.OutputStream.Write(content, 0, content.Length);
        }

        /// <summary>
        /// This should be ok since we are only serving over localhost or a local area network
        /// Don't look at me like that :/
        /// </summary>
        /// <param name="response"></param>
        /// <param name="requestPath"></param>
        private void TryServeAddons(HttpListenerResponse response, string requestPath)
        {
            // Handle missing addons folder when serving
            if(string.IsNullOrEmpty(AddonService.AddonsPath))
            {
                RespondWithCode(response, HttpStatusCode.InternalServerError, "Addons folder not found");
                return;
            }

            // Get absolute path to addons directory
            var addonsDirectory = Path.GetFullPath(AddonService.AddonsPath);
            // Ensure addons directory path has a trailing path separator
            addonsDirectory = Path.TrimEndingDirectorySeparator(addonsDirectory) + Path.DirectorySeparatorChar;
            
            // Unescape the request url
            var requestedPath = Uri.UnescapeDataString(requestPath);

            // Request url must be based on addons directory
            if (!(requestedPath == "/addons" || requestedPath.StartsWith("/addons/")))
            {
                RespondWithCode(response,  HttpStatusCode.NotFound, "Folder not found");
                return;
            }

            requestedPath = requestedPath.Substring("/addons".Length).TrimStart('/');
            
            // Try to make request url based on absolute addons directory
            var requestedFilePath = Path.Combine(addonsDirectory, requestedPath);
            requestedFilePath = Path.GetFullPath(requestedFilePath);

            // If result is not based on absolute addons directory, deny the request
            if (!requestedFilePath.StartsWith(addonsDirectory, StringComparison.OrdinalIgnoreCase))
            {
                RespondWithCode(response, HttpStatusCode.Forbidden, "Forbidden");
                return;
            }

            // If the request hits a directory, attempt to resolve to index.html
            if (Directory.Exists(requestedFilePath))
            {
                // Path doesn't end with /, it's requesting the directory as a file
                if (!requestPath.EndsWith('/'))
                {
                    // Redirect the browser into the directory
                    response.Redirect(requestPath + "/");
                    return;
                }

                // Handle the /addons/ root, serve index of addons
                if (requestedFilePath.Equals(addonsDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    ServeAddonIndex(response);
                    return;
                }

                // Requesting a directory, attempt to serve index.html from the directory
                requestedFilePath = Path.Combine(requestedFilePath, "index.html");
            }
            
            //Serve file
            Logger.Log("[AddonService] Serving {0}", requestedFilePath);

            if (!File.Exists(requestedFilePath))
            {
                Logger.LogError("[AddonService] File does not exist");
                RespondWithCode(response, HttpStatusCode.NotFound, "File Not Found");
                return;
            }

            RespondFile(response, requestedFilePath);
        }

        private void ServeAddonIndex(HttpListenerResponse response)
        {
            Logger.Log("[AddonService] Serving addon index");
            
            var sb = new StringBuilder();
            sb.Append("<html><head><title>Rocksniffer Addon Index</title></head><body>");
            sb.Append("<h1>Available Addons:</h1>");

            sb.Append("<ul>");
            foreach (var dir in Directory.GetDirectories(AddonService.AddonsPath))
            {
                var addon = Path.GetFileName(dir);

                //Skip the deps folder
                if (addon.Equals("_deps")) continue;

                sb.Append($"<li><a href='/addons/{Uri.EscapeDataString(addon)}/'>{WebUtility.HtmlEncode(addon)}</a></li>");
            }
            sb.Append("</ul>");
            sb.Append("</body></html>");

            RespondText(response, sb.ToString(), "text/html");
        }
    }
}
