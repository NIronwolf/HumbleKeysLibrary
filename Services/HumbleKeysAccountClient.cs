using HumbleKeys.Models;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace HumbleKeys.Services
{
    /// <summary>
    /// Talks to Humble's redesigned site (2026): Ory Kratos login on auth.humblebundle.com, session check at
    /// /api/auth/session-status, and library data parsed from the /home/library pages (see HumbleLibraryParser).
    /// The old JSON APIs (/api/v1/order, /api/v1/orders, /api/v1/user/order) are gone.
    /// </summary>
    public class HumbleKeysAccountClient : IDisposable
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IWebView webView;
        private const string loginUrl = @"https://auth.humblebundle.com/self-service/login/browser?return_to=https%3A%2F%2Fwww.humblebundle.com%2Fhome%2Flibrary";
        private const string libraryUrl = @"https://www.humblebundle.com/home/library";
        private const string libraryItemUrlMask = @"https://www.humblebundle.com/home/library/{0}";
        private const string sessionStatusUrl = @"https://www.humblebundle.com/api/auth/session-status";
        private const string loginRedirectMarker = "self-service/login/browser";
        private const string subscriptionCategory = "subscriptioncontent";
        private static readonly string debugPath = Path.Combine(Path.GetTempPath(), "HumbleKeysDebug");

        public HumbleKeysAccountClient(IWebView webView) { this.webView = webView; }

        // Kept for the plugin's constructor call; the old order cache does not apply to the new site.
        public HumbleKeysAccountClient(IWebView webView, IHumbleKeysAccountClientSettings clientSettings) : this(webView) { }

        public void Login()
        {
            webView.LoadingChanged += (s, e) =>
            {
                // Keep this handler synchronous: awaiting the web view from here deadlocks Playnite.
                var address = webView.GetCurrentAddress() ?? string.Empty;
                if (!e.IsLoading && address.StartsWith(libraryUrl, StringComparison.OrdinalIgnoreCase))
                {
                    webView.Close();
                }
            };

            webView.DeleteDomainCookies(".humblebundle.com");
            webView.DeleteDomainCookies("www.humblebundle.com");
            webView.DeleteDomainCookies("auth.humblebundle.com");
            webView.Navigate(loginUrl);
            webView.OpenDialog();
        }

        public bool GetIsUserLoggedIn()
        {
            webView.NavigateAndWait(sessionStatusUrl);
            var status = webView.GetPageText() ?? string.Empty;
            if (!status.Contains("\"status\""))
            {
                WriteDebug("session-status.txt", status);
                logger.Warn("Humble session check returned an unexpected response.");
                return false;
            }
            return status.Contains("\"authenticated\"");
        }

        /// <summary>Product entitlement ids (bundles, Choice months, store purchases) from /home/library.</summary>
        internal List<string> GetLibraryKeys()
        {
            webView.NavigateAndWait(libraryUrl);
            var source = webView.GetPageSource() ?? string.Empty;
            var ids = HumbleLibraryParser.GetEntitlementIds(source);
            if (ids.Count > 0)
            {
                logger.Info($"Humble library lists {ids.Count} entitlements");
                return ids;
            }

            WriteDebug("library.html", source);
            if (source.Contains(loginRedirectMarker) || !GetIsUserLoggedIn())
                throw new Exception("User is not authenticated.");
            throw new Exception($"Signed in, but no purchases were found on the Humble library page. Page saved to {debugPath}");
        }

        internal IEnumerable<Order> GetOrders(List<string> entitlementIds, bool includeChoiceMonths, bool includeDrmFree,
            CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            foreach (var id in entitlementIds)
            {
                if (cancellationToken.IsCancellationRequested) yield break;

                webView.NavigateAndWait(string.Format(libraryItemUrlMask, id));
                var source = webView.GetPageSource() ?? string.Empty;
                var item = HumbleLibraryParser.GetLibraryItem(source);
                if (item == null)
                {
                    WriteDebug($"item-{id}.html", source);
                    logger.Error($"Humble library item {id}: no item data on the page; saved to {debugPath}");
                    continue;
                }

                var order = HumbleLibraryParser.ToOrder(item, includeDrmFree, now);
                if (!includeChoiceMonths && string.Equals(order.product.category, subscriptionCategory, StringComparison.Ordinal))
                {
                    logger.Trace($"Skipping Choice month '{order.product.human_name}' (Choice import is off)");
                    continue;
                }

                logger.Trace($"GetOrders: '{order.product.human_name}' has {order.tpkd_dict.all_tpks.Count} importable entries");
                yield return order;
            }
        }

        static void WriteDebug(string name, string content)
        {
            try
            {
                Directory.CreateDirectory(debugPath);
                File.WriteAllText(Path.Combine(debugPath, name), content ?? string.Empty);
            }
            catch (Exception e) { logger.Warn(e, "Unable to write Humble Keys debug file"); }
        }

        public void Dispose()
        {
            webView?.Dispose();
        }
    }
}
