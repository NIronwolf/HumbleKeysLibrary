using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HumbleKeys.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HumbleKeys.Services
{
    /// <summary>
    /// Parses Humble's redesigned (Next.js, 2026) library pages. The data sits in the React Server
    /// Components payload that the server streams into the page as self.__next_f.push([1,"..."]) scripts.
    ///   /home/library            -> one entry per product entitlement (bundle, Choice month, ...)
    ///   /home/library/{id}       -> "userLibraryItem" with entitlements.keys[] and entitlements.downloads[]
    /// </summary>
    public static class HumbleLibraryParser
    {
        public const string DrmFreeKeyType = "drmfree";
        static readonly string[] DrmFreeGamePlatforms = { "windows", "mac", "linux" };

        static readonly Regex PushRegex = new Regex(@"self\.__next_f\.push\(\[1,""((?:[^""\\]|\\.)*)""\]\)", RegexOptions.Compiled);
        static readonly Regex EntitlementRegex = new Regex(
            @"\{""id"":""([0-9a-f-]{36})"",""title"":""(?:[^""\\]|\\.)*"",""subTitle"":[^,]*,""itemType"":""content-entitlement""",
            RegexOptions.Compiled);

        /// <summary>Concatenated, unescaped RSC payload of a page.</summary>
        public static string GetPayload(string pageSource)
        {
            if (string.IsNullOrEmpty(pageSource)) return string.Empty;
            var sb = new StringBuilder();
            foreach (Match m in PushRegex.Matches(pageSource))
            {
                try { sb.Append(JsonConvert.DeserializeObject<string>("\"" + m.Groups[1].Value + "\"")); }
                catch (JsonException) { }
            }
            return sb.ToString();
        }

        /// <summary>Product entitlement ids listed on /home/library, in page order, without duplicates.</summary>
        public static List<string> GetEntitlementIds(string librarySource)
        {
            var payload = GetPayload(librarySource);
            return EntitlementRegex.Matches(payload).Cast<Match>().Select(m => m.Groups[1].Value).Distinct().ToList();
        }

        /// <summary>The "userLibraryItem" object on /home/library/{id}, or null.</summary>
        public static JObject GetLibraryItem(string itemSource)
        {
            var payload = GetPayload(itemSource);
            const string marker = "\"userLibraryItem\":";
            var i = payload.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return null;
            var json = Balanced(payload, i + marker.Length);
            if (json == null) return null;
            try { return JObject.Parse(json); }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// Builds an Order in the shape the import code already understands. GameIds come out as
        /// "{key or download id}_{entitlement id}", which are stable across imports.
        /// </summary>
        public static Order ToOrder(JObject item, bool includeDrmFree, DateTime nowUtc)
        {
            var entitlementId = (string)item["id"];
            var title = (string)item["title"] ?? string.Empty;
            var type = (string)item["type"] ?? string.Empty;
            var order = new Order
            {
                gamekey = entitlementId,
                product = new Order.Product { category = type, human_name = title, machine_name = entitlementId },
                tpkd_dict = new Order.TpkdDict { all_tpks = new List<Order.TpkdDict.Tpk>() },
                subproducts = new List<Order.SubProduct>(),
            };

            var keys = item["entitlements"]?["keys"] as JArray ?? new JArray();
            foreach (var key in keys.OfType<JObject>())
            {
                order.tpkd_dict.all_tpks.Add(KeyToTpk(key, entitlementId, nowUtc));
            }

            var downloads = item["entitlements"]?["downloads"] as JArray ?? new JArray();
            foreach (var dl in downloads.OfType<JObject>())
            {
                var platforms = (dl["downloads"] as JArray ?? new JArray()).OfType<JObject>()
                    .Select(d => (string)d["platform"]).Where(p => p != null).Distinct().ToList();
                if (!platforms.Intersect(DrmFreeGamePlatforms).Any()) continue;
                if (string.Equals((string)dl["giftStatus"], "gifted", StringComparison.OrdinalIgnoreCase)) continue;
                order.drmfree_game_ids.Add($"{(string)dl["id"]}_{entitlementId}");
                if (!includeDrmFree) continue;

                order.tpkd_dict.all_tpks.Add(new Order.TpkdDict.Tpk
                {
                    machine_name = (string)dl["id"],
                    gamekey = entitlementId,
                    key_type = DrmFreeKeyType,
                    human_name = (string)dl["title"],
                    visible = true,
                    redeemed_key_val = null,
                    platforms = platforms,
                });
            }
            return order;
        }

        /// <summary>
        /// One key as a Tpk. Gifted keys are kept with is_gifted set; the import decides what to do with them.
        /// </summary>
        public static Order.TpkdDict.Tpk KeyToTpk(JObject key, string productId, DateTime nowUtc)
        {
            var gifted = string.Equals((string)key["giftStatus"], "gifted", StringComparison.OrdinalIgnoreCase);
            var revealed = !string.IsNullOrEmpty(Str(key["redeemedAt"])) ||
                           !string.IsNullOrEmpty(Str(key["redemptionData"]?["keyFormatted"]));
            var expired = (bool?)key["expired"] == true || IsPast(Str(key["unavailableAfter"]), nowUtc);
            return new Order.TpkdDict.Tpk
            {
                machine_name = (string)key["id"],
                gamekey = productId,
                key_type = (string)key["type"] ?? string.Empty,
                human_name = (string)key["title"],
                visible = true,
                instructions_html = Str(key["instructionsHtml"]),
                // Only whether a key was revealed matters to the import; never store the key itself.
                redeemed_key_val = revealed ? new JValue("revealed") : null,
                is_expired = expired && !revealed && !gifted,
                is_gifted = gifted,
                redeem_by = Str(key["unavailableAfter"]),
            };
        }

        /// <summary>
        /// Reads one response of the filterUserLibrary server action (the Purchased tab): an RSC stream whose
        /// rows look like 1:{"results":[...],"pagination":{"page":1,"totalPages":13,"totalDocs":2424},"success":true}.
        /// </summary>
        public static bool TryParseLibraryPage(string rsc, out List<JObject> results, out int totalPages)
        {
            results = new List<JObject>();
            totalPages = 0;
            if (string.IsNullOrEmpty(rsc)) return false;
            foreach (var line in rsc.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon < 1 || colon + 1 >= line.Length || line[colon + 1] != '{') continue;
                if (line.IndexOf("\"results\"", colon, StringComparison.Ordinal) < 0) continue;
                JObject o;
                try { o = JObject.Parse(line.Substring(colon + 1)); }
                catch (JsonException) { continue; }
                if ((bool?)o["success"] != true || !(o["results"] is JArray arr)) continue;
                results = arr.OfType<JObject>().ToList();
                totalPages = (int?)o["pagination"]?["totalPages"] ?? 0;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Builds one Order per purchase (productEntitlementId) from Purchased-tab results. Each result is one
        /// content entitlement (a game) with its keys and downloads inline. Download platforms are not part of
        /// this data; they come from the product page when DRM-free import is on.
        /// </summary>
        public static List<Order> OrdersFromLibraryResults(IEnumerable<JObject> results, DateTime nowUtc)
        {
            var orders = new Dictionary<string, Order>();
            foreach (var r in results)
            {
                if (!string.Equals((string)r["itemType"], "content-entitlement", StringComparison.Ordinal)) continue;
                var productId = (string)r["productEntitlementId"] ?? (string)r["id"];
                if (string.IsNullOrEmpty(productId)) continue;
                if (!orders.TryGetValue(productId, out var order))
                {
                    var bundle = (string)r["subTitle"] ?? (string)r["title"] ?? string.Empty;
                    var isMonth = bundle.Contains("Humble Choice") || bundle.Contains("Humble Monthly");
                    order = new Order
                    {
                        gamekey = productId,
                        product = new Order.Product { category = isMonth ? SubscriptionCategory : "bundle", human_name = bundle, machine_name = productId },
                        tpkd_dict = new Order.TpkdDict { all_tpks = new List<Order.TpkdDict.Tpk>() },
                        subproducts = new List<Order.SubProduct>(),
                    };
                    orders[productId] = order;
                }

                foreach (var key in (r["entitlements"]?["keys"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    order.tpkd_dict.all_tpks.Add(KeyToTpk(key, productId, nowUtc));
                }
                foreach (var dl in (r["entitlements"]?["downloads"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    if (string.Equals((string)dl["giftStatus"], "gifted", StringComparison.OrdinalIgnoreCase)) continue;
                    order.drmfree_game_ids.Add($"{(string)dl["id"]}_{productId}");
                }
            }
            return orders.Values.ToList();
        }

        public const string SubscriptionCategory = "subscriptioncontent";

        static string Str(JToken t) => t == null || t.Type == JTokenType.Null ? null : t.ToString();

        static bool IsPast(string isoDate, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(isoDate)) return false;
            return DateTime.TryParse(isoDate, CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d < nowUtc;
        }

        static string Balanced(string s, int start)
        {
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var j = start; j < s.Length; j++)
            {
                var c = s[j];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth == 0) return s.Substring(start, j - start + 1);
                }
            }
            return null;
        }
    }
}
