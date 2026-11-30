using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DayouImageToolsUpdater
{
    internal sealed class GiteeReleaseInfo
    {
        public Version Version;
        public string TagName;
        public string Name;
        public string Notes;
        public string PublishedAt;
        public string AssetName;
        public string AssetUrl;
        public string AssetDigest;
        public long AssetSize;
    }

    internal static class GiteeReleaseClient
    {
        private const string RepositoryPath = "/dayouAI777/daya-image-viewer";
        private const string ReleasesApi = "https://gitee.com/api/v5/repos" + RepositoryPath + "/releases";
        private const string PackagePrefix = "dayou-image-tools-v";
        private const int MaximumJsonLength = 4 * 1024 * 1024;
        private const long MaximumAssetSize = 2L * 1024L * 1024L * 1024L;
        private const int MaximumNetworkAttempts = 3;

        static GiteeReleaseClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        }

        public static GiteeReleaseInfo GetLatestRelease(Action<int> retrying)
        {
            string json = ReadJson(ReleasesApi + "/latest", true, retrying);
            if (json == null) return null;

            Dictionary<string, object> releaseData = ParseJson<Dictionary<string, object>>(json);
            string tag = GetString(releaseData, "tag_name");
            Version version = ParseTagVersion(tag);
            long releaseId = GetLong(releaseData, "id");
            if (releaseId <= 0)
                throw new InvalidDataException("Gitee 发行版编号无效。");

            // Gitee's latest-release response omits attachment sizes.
            string attachmentsJson = ReadJson(ReleasesApi + "/" + releaseId.ToString(CultureInfo.InvariantCulture) + "/attach_files", false, retrying);
            object[] attachments = ParseJson<object[]>(attachmentsJson);
            string packageName = PackagePrefix + tag.TrimStart('v') + ".dayouupdate";
            Dictionary<string, object> updateAsset = null;
            foreach (object item in attachments)
            {
                Dictionary<string, object> candidate = item as Dictionary<string, object>;
                if (String.Equals(GetString(candidate, "name"), packageName, StringComparison.Ordinal))
                {
                    if (updateAsset != null)
                        throw new InvalidDataException("Gitee 发行版含有重名的更新包。");
                    updateAsset = candidate;
                }
            }
            if (updateAsset == null)
                throw new InvalidDataException("Gitee 最新发行版没有附带 " + packageName + "。");

            string assetUrl = GetString(updateAsset, "browser_download_url");
            Uri parsedAssetUrl;
            if (!Uri.TryCreate(assetUrl, UriKind.Absolute, out parsedAssetUrl) || !IsRepositoryAssetUrl(parsedAssetUrl, tag, packageName))
                throw new InvalidDataException("Gitee 发行版更新包链接无效。");

            long size = GetLong(updateAsset, "size");
            if (size <= 0 || size > MaximumAssetSize)
                throw new InvalidDataException("Gitee 发行版更新包大小无效或超过 2 GB 限制。");

            string notes = GetString(releaseData, "body").Replace("\r\n", "\n");
            string digestPattern = @"^SHA256 \(" + Regex.Escape(packageName) + @"\): ([0-9a-fA-F]{64})[ \t]*$";
            MatchCollection digests = Regex.Matches(notes, digestPattern, RegexOptions.Multiline);
            if (digests.Count != 1)
                throw new InvalidDataException("Gitee 发行版缺少唯一、有效的更新包 SHA-256。");

            return new GiteeReleaseInfo
            {
                Version = version,
                TagName = tag,
                Name = GetString(releaseData, "name"),
                Notes = Regex.Replace(notes, digestPattern, String.Empty, RegexOptions.Multiline).Trim(),
                PublishedAt = GetString(releaseData, "created_at"),
                AssetName = packageName,
                AssetUrl = assetUrl,
                AssetDigest = digests[0].Groups[1].Value,
                AssetSize = size
            };
        }

        private static T ParseJson<T>(string json) where T : class
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = MaximumJsonLength };
            try
            {
                T result = serializer.Deserialize<T>(json);
                if (result == null) throw new InvalidDataException("Gitee 没有返回发行版信息。");
                return result;
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("Gitee 返回的发行版信息无法解析。", ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException("Gitee 返回的发行版信息无法解析。", ex);
            }
        }

        private static string ReadJson(string apiUrl, bool allowNotFound, Action<int> retrying)
        {
            for (int attempt = 1; attempt <= MaximumNetworkAttempts; attempt++)
            {
                try
                {
                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(apiUrl);
                    request.Method = "GET";
                    request.Accept = "application/json";
                    request.UserAgent = "DayouImageToolsUpdater";
                    request.AllowAutoRedirect = false;
                    request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    request.Timeout = 45000;
                    request.ReadWriteTimeout = 60000;

                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new InvalidDataException("Gitee API 返回了非预期响应。");
                        StringBuilder json = new StringBuilder();
                        char[] buffer = new char[4096];
                        int read;
                        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (json.Length + read > MaximumJsonLength)
                                throw new InvalidDataException("Gitee 发行版信息超过大小限制。");
                            json.Append(buffer, 0, read);
                        }
                        return json.ToString();
                    }
                }
                catch (WebException ex)
                {
                    HttpWebResponse response = ex.Response as HttpWebResponse;
                    if (allowNotFound && response != null && response.StatusCode == HttpStatusCode.NotFound)
                    {
                        response.Dispose();
                        return null;
                    }
                    if (!IsTransientNetworkFailure(ex) || attempt == MaximumNetworkAttempts)
                    {
                        string detail = ReadErrorResponse(response);
                        string diagnostic = ex.Status + "：" + ex.Message;
                        if (ex.InnerException != null && !String.IsNullOrWhiteSpace(ex.InnerException.Message))
                            diagnostic += "（" + ex.InnerException.Message + "）";
                        throw new IOException("无法读取 Gitee Releases。网络诊断：" + diagnostic + (String.IsNullOrWhiteSpace(detail) ? "" : "\n" + detail), ex);
                    }
                    if (response != null) response.Dispose();
                    NotifyRetry(retrying, attempt + 1);
                    Thread.Sleep(RetryDelay(attempt));
                }
                catch (IOException ex)
                {
                    if (attempt == MaximumNetworkAttempts)
                        throw new IOException("连接 Gitee 检查更新失败，已自动重试 " + MaximumNetworkAttempts + " 次。网络诊断：" + ex.Message, ex);
                    NotifyRetry(retrying, attempt + 1);
                    Thread.Sleep(RetryDelay(attempt));
                }
            }

            throw new IOException("无法读取 Gitee 发行版。");
        }

        public static string DownloadAsset(GiteeReleaseInfo release, Action<long, long> progress, Action<int> retrying)
        {
            if (release == null)
                throw new ArgumentNullException("release");
            Uri uri = new Uri(release.AssetUrl);
            if (!IsRepositoryAssetUrl(uri, release.TagName, release.AssetName))
                throw new InvalidDataException("更新包下载链接不是受支持的 Gitee HTTPS 地址。");

            string downloadDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "大有图片工具", "Downloads");
            Directory.CreateDirectory(downloadDirectory);
            string fileName = Path.GetFileName(release.AssetName);
            if (String.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".dayouupdate", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新包文件名无效。");
            string destination = Path.Combine(downloadDirectory, "大有图片工具_" + release.Version + ".dayouupdate");
            string partial = destination + ".download";
            if (File.Exists(partial)) File.Delete(partial);
            for (int attempt = 1; attempt <= MaximumNetworkAttempts; attempt++)
            {
                try
                {
                    using (HttpWebResponse response = OpenAsset(uri))
                    {
                        long total = response.ContentLength > 0 ? response.ContentLength : release.AssetSize;
                        if (response.ContentLength > MaximumAssetSize || (response.ContentLength > 0 && response.ContentLength != release.AssetSize))
                            throw new InvalidDataException("下载包大小与 Gitee Release 清单不一致。");

                        long received = 0;
                        byte[] buffer = new byte[128 * 1024];
                        using (Stream input = response.GetResponseStream())
                        using (FileStream output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            int read;
                            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                received += read;
                                if (received > MaximumAssetSize || received > release.AssetSize)
                                    throw new InvalidDataException("下载包超过 Gitee Release 清单声明的大小。");
                                output.Write(buffer, 0, read);
                                if (progress != null)
                                    progress(received, total);
                            }
                            output.Flush();
                        }

                        if (received != release.AssetSize)
                            throw new IOException("下载中断：实际大小与 Gitee Release 清单不一致，正在自动重试。");
                    }

                    string actual = ComputeSha256(partial);
                    if (!String.Equals(actual, release.AssetDigest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("更新包 SHA-256 与 Gitee 发行版摘要不一致。");

                    if (File.Exists(destination)) File.Delete(destination);
                    File.Move(partial, destination);
                    return destination;
                }
                catch (Exception ex)
                {
                    bool retryable = IsTransientDownloadFailure(ex);
                    if (!retryable || attempt == MaximumNetworkAttempts)
                    {
                        try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                        if (retryable)
                            throw new IOException("更新包下载在自动重试 " + MaximumNetworkAttempts + " 次后仍失败。网络诊断：" + ex.Message, ex);
                        throw;
                    }
                    try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                    NotifyRetry(retrying, attempt + 1);
                    Thread.Sleep(RetryDelay(attempt));
                }
            }
            throw new IOException("更新包下载失败。");
        }

        private static HttpWebResponse OpenAsset(Uri uri)
        {
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                if (!IsTrustedAssetHost(uri))
                    throw new InvalidDataException("Gitee 更新包重定向到了不受信任的主机。");
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
                request.Method = "GET";
                request.AllowAutoRedirect = false;
                request.UserAgent = "DayouImageToolsUpdater";
                request.Accept = "application/octet-stream";
                request.Timeout = 60000;
                request.ReadWriteTimeout = 90000;
                HttpWebResponse response = (HttpWebResponse)request.GetResponse();
                if (response.StatusCode == HttpStatusCode.OK)
                    return response;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    string location = response.Headers["Location"];
                    if ((status != 301 && status != 302 && status != 303 && status != 307 && status != 308) ||
                        String.IsNullOrEmpty(location) || !Uri.TryCreate(uri, location, out uri))
                        throw new InvalidDataException("Gitee 下载返回了非预期响应。");
                }
            }
            throw new InvalidDataException("Gitee 更新包重定向次数过多。");
        }

        private static bool IsTransientDownloadFailure(Exception error)
        {
            if (error is InvalidDataException)
                return false;
            WebException webError = error as WebException;
            if (webError != null)
                return IsTransientNetworkFailure(webError);
            return error is IOException;
        }

        private static bool IsTransientNetworkFailure(WebException error)
        {
            switch (error.Status)
            {
                case WebExceptionStatus.Timeout:
                case WebExceptionStatus.ConnectFailure:
                case WebExceptionStatus.NameResolutionFailure:
                case WebExceptionStatus.ProxyNameResolutionFailure:
                case WebExceptionStatus.ReceiveFailure:
                case WebExceptionStatus.SendFailure:
                case WebExceptionStatus.ConnectionClosed:
                case WebExceptionStatus.KeepAliveFailure:
                case WebExceptionStatus.PipelineFailure:
                    return true;
            }

            HttpWebResponse response = error.Response as HttpWebResponse;
            return response != null && ((int)response.StatusCode == 408 || (int)response.StatusCode == 429 || (int)response.StatusCode >= 500);
        }

        private static int RetryDelay(int failedAttempt)
        {
            return failedAttempt * 1200;
        }

        private static void NotifyRetry(Action<int> retrying, int nextAttempt)
        {
            if (retrying != null)
                retrying(nextAttempt);
        }

        private static Version ParseTagVersion(string tag)
        {
            Version version;
            if (!Regex.IsMatch(tag ?? String.Empty, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
                !Version.TryParse(tag.Substring(1), out version))
                throw new InvalidDataException("Gitee 发行版标签必须是 v1.2.3 这类版本号。");
            return UpdatePackageReader.NormalizeVersion(version);
        }

        private static string GetString(Dictionary<string, object> data, string key)
        {
            if (data == null || !data.ContainsKey(key) || data[key] == null)
                return String.Empty;
            return Convert.ToString(data[key], CultureInfo.InvariantCulture) ?? String.Empty;
        }

        private static long GetLong(Dictionary<string, object> data, string key)
        {
            object value;
            if (data == null || !data.TryGetValue(key, out value) || value == null)
                return 0;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static bool IsRepositoryAssetUrl(Uri uri, string tag, string packageName)
        {
            return IsTrustedAssetHost(uri) && uri.Host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase) &&
                uri.AbsolutePath.Equals(RepositoryPath + "/releases/download/" + tag + "/" + packageName, StringComparison.OrdinalIgnoreCase) &&
                String.IsNullOrEmpty(uri.Query) && String.IsNullOrEmpty(uri.Fragment);
        }

        private static bool IsTrustedAssetHost(Uri uri)
        {
            return uri != null && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && String.IsNullOrEmpty(uri.UserInfo) &&
                (uri.Host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.Equals("foruda.gitee.com", StringComparison.OrdinalIgnoreCase));
        }

        private static string ComputeSha256(string path)
        {
            using (FileStream stream = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder value = new StringBuilder(hash.Length * 2);
                foreach (byte item in hash)
                    value.Append(item.ToString("x2", CultureInfo.InvariantCulture));
                return value.ToString();
            }
        }

        private static string ReadErrorResponse(HttpWebResponse response)
        {
            if (response == null)
                return String.Empty;
            using (response)
            using (Stream stream = response.GetResponseStream())
            {
                if (stream == null) return String.Empty;
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string text = reader.ReadToEnd();
                    if (text.Length > 500) text = text.Substring(0, 500);
                    return text;
                }
            }
        }
    }
}
