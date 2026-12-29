using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Spectre.Console;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UmamusumeDeserializeDB5.Generator
{
    /// <summary>
    /// 抓取 Ebot 站点（ebot-uma.cn）的预计算数据，生成 skill_course_factor.br 与 skill_champion_meeting.br。
    /// 站点无 API：赛道/技能/档位在 shot.html 引用的脚本（EBD["spData"]），因子与继承 id 在同页的
    /// EBD["studScoreData"]；database.html 引用的脚本里 EBD["dbCore"] 给技能表、EBD["dbSim"] 给 ref 表；
    /// 马身在 db/&lt;courseId&gt;.js（JSONP）。
    /// 文件名与页面顺序都会变，一律按 EBD 键定位；找不到就报错，不做静默降级。
    /// 每次运行都重新抓取，不做本地缓存。
    /// </summary>
    internal static class EbotData
    {
        public const string COURSE_FACTOR_FILE = "skill_course_factor.br";
        public const string CHAMPION_MEETING_FILE = "skill_champion_meeting.br";

        const string BaseUrl = "https://ebot-uma.cn/";
        const int TimeoutSeconds = 120;
        static readonly string[] Styles = ["逃", "先", "差", "追"];
        const string DbcMarker = "window.__dbc(";

        public static async Task<bool> GenerateAsync(string outputDir)
        {
            if (!Data.Config.UseEbot)
            {
                AnsiConsole.MarkupLine("[grey]Ebot 数据包已跳过（appsettings.json -> UseEbot = false）[/]");
                return false;
            }

            try
            {
                await GenerateCoreAsync(outputDir);
                return true;
            }
            catch (Exception e)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape($"Ebot 数据包生成失败：{e.Message}")}[/]");
                AnsiConsole.MarkupLine("[yellow]已跳过 Ebot 数据包，主数据生成继续[/]");
                return false;
            }
        }

        static async Task GenerateCoreAsync(string outputDir)
        {
            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(outputDir);

            using var http = CreateHttpClient();

            AnsiConsole.MarkupLine("[grey]抓取 Ebot 站点数据…[/]");
            var shotHtml = await FetchTextAsync(http, BaseUrl + "shot.html");
            var shotPacks = await FetchEbdSourcesAsync(http, shotHtml, "spData", "studScoreData");
            var (spSource, spUrl) = shotPacks["spData"];
            var sp = ParseEbd(spSource, "spData");
            var shotData = ParseEbd(shotPacks["studScoreData"].Text, "studScoreData");
            var version = (string?)sp["v"] ?? string.Empty;
            if (version.Length == 0)
                throw new InvalidOperationException("spData 缺少版本号 v");

            var (refMap, seasons, dbHtml, dbCoreSource, dbSimSource) = await FetchDatabaseAsync(http);
            AnsiConsole.MarkupLine($"[grey]站点版本 {Markup.Escape(version)}，spData 来自 {Markup.Escape(spUrl)}[/]");

            var up = ((JArray)sp["up"]!).Select(u => (string)u[0]!).ToList();
            if (up.Count == 0)
                throw new InvalidOperationException("upcoming 为空，无法确定大赛赛道");

            // 竞技场：courses 里 jjc-* 的虚拟赛道
            var jjc = ((JArray)sp["courses"]!)
                .Where(c => ((string)c[0]!).StartsWith("jjc-", StringComparison.Ordinal))
                .Select(c => (string)c[0]!)
                .ToList();

            // 往期大赛：g1 非空的赛道
            var g1 = (sp["g1"] as JObject)?.Properties()
                .Where(p => p.Value is JArray arr && arr.Count > 0)
                .Select(p => p.Name)
                .ToList() ?? [];

            // skill_course_factor = 当期大赛 + 竞技场，只含档位
            var cfCids = up.Concat(jjc).Distinct().ToList();
            var coursePkg = BuildCourseFactor(sp, shotData, refMap, seasons, spSource, version, cfCids, up, jjc);
            var cfPath = Path.Combine(outputDir, COURSE_FACTOR_FILE);
            SaveBr(cfPath, coursePkg);

            // skill_champion_meeting = 当期大赛 + 往期大赛(G1)，只含马身
            var cmCids = up.Concat(g1).Distinct().ToList();
            var cmCourses = new JArray(((JArray)sp["courses"]!)
                .Where(c => cmCids.Contains((string)c[0]!))
                .Select(c => c.DeepClone()));
            var meetingPkg = await BuildChampionMeetingAsync(
                http, cmCids, cmCourses, version, up, g1, dbHtml, dbCoreSource, dbSimSource);
            var cmPath = Path.Combine(outputDir, CHAMPION_MEETING_FILE);
            SaveBr(cmPath, meetingPkg);

            SelfCheck(cfPath, cmPath, cfCids, cmCids, seasons.Count);

            sw.Stop();
            AnsiConsole.MarkupLine(
                $"[green]Ebot 数据包完成[/] 技能 {meetingPkg["meta"]!["skillCount"]} / 赛季技能 {seasons.Count} / " +
                $"{COURSE_FACTOR_FILE} 赛道 {cfCids.Count}（大赛 {up.Count} + 竞技场 {jjc.Count}）{new FileInfo(cfPath).Length} B / " +
                $"{CHAMPION_MEETING_FILE} 赛道 {((JArray)meetingPkg["meta"]!["courses"]!).Count}（目标 {cmCids.Count}）{new FileInfo(cmPath).Length} B / " +
                $"{sw.Elapsed.TotalSeconds:F1}s");
        }

        // ---------- 抓取 ----------

        static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                // 站点证书链异常
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AutomaticDecompression = System.Net.DecompressionMethods.All
            };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/152.0.0.0 Safari/537.36");
            return http;
        }

        static async Task<string> FetchTextAsync(HttpClient http, string url)
        {
            using var resp = await http.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            return Encoding.UTF8.GetString(await resp.Content.ReadAsByteArrayAsync());
        }

        /// <summary>按 EBD 键在页面引用的脚本里定位数据源，同一页面只顺序抓一遍脚本</summary>
        static async Task<Dictionary<string, (string Text, string Url)>> FetchEbdSourcesAsync(
            HttpClient http, string pageHtml, params string[] keys)
        {
            var found = new Dictionary<string, (string Text, string Url)>();
            foreach (var src in FindScriptSrcs(pageHtml))
            {
                if (found.Count == keys.Length)
                    break;
                if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;
                var url = new Uri(new Uri(BaseUrl), src).ToString();
                var text = await FetchTextAsync(http, url);
                foreach (var key in keys)
                {
                    if (found.ContainsKey(key))
                        continue;
                    if (text.Contains(EbdMarker(key), StringComparison.Ordinal))
                        found[key] = (text, url);
                }
            }

            var missing = keys.Where(k => !found.ContainsKey(k)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException(
                    "页面引用的脚本里没有这些 EBD 键：" + string.Join(", ", missing) + "，站点结构可能已变化");
            return found;
        }

        static string EbdMarker(string key) => "[\"" + key + "\"]=";

        static async Task<(Dictionary<string, long> RefMap, Dictionary<string, string> Seasons,
            string Html, string CoreSource, string SimSource)> FetchDatabaseAsync(HttpClient http)
        {
            var html = await FetchTextAsync(http, BaseUrl + "database.html");

            var packs = await FetchEbdSourcesAsync(http, html, "dbSim", "dbCore");

            // ref：dbSim 的 ref 表，只取整数项
            var map = new Dictionary<string, long>();
            var sim = ParseEbd(packs["dbSim"].Text, "dbSim");
            foreach (var p in ((JObject)sim["ref"]!).Properties())
                if (p.Value.Type == JTokenType.Integer)
                    map[p.Name] = (long)p.Value;

            // 技能赛季：dbCore.skills[i][9] 原文（「春天」「秋或冬」「春或樱花季」），按原文保留、不做首字压缩
            var seasons = new Dictionary<string, string>();
            var core = ParseEbd(packs["dbCore"].Text, "dbCore");
            foreach (var s in (JArray)core["skills"]!)
            {
                if (s is not JArray row || row.Count < 10 || row[0]?.Type != JTokenType.Integer)
                    continue;
                var raw = (string?)row[9] ?? string.Empty;
                if (raw.Length == 0 || raw.IndexOfAny(['春', '夏', '秋', '冬']) < 0)
                    continue;
                seasons[((long)row[0]!).ToString()] = raw;
            }
            if (seasons.Count == 0)
                throw new InvalidOperationException("dbCore.skills 第 9 列没有赛季标记，站点结构可能已变化");

            return (map, seasons, html, packs["dbCore"].Text, packs["dbSim"].Text);
        }

        /// <summary>
        /// 调 tools/ebot-body/calc.cjs，用站点模拟器引擎离线算每赛道每跑法的单独马身。
        /// 失败或 Node 不可用时返回 null，调用方回退到站点预计算表（db/&lt;cid&gt;.js）。
        /// </summary>
        static async Task<JObject?> TryBuildSimulatorBodyAsync(
            List<string> courseIds, string dbHtml, string coreSource, string simSource)
        {
            var tool = Path.Combine(AppContext.BaseDirectory, "tools", "ebot-body", "calc.cjs");
            if (!File.Exists(tool))
            {
                AnsiConsole.MarkupLine("[yellow]找不到 tools/ebot-body/calc.cjs，马身沿用站点预计算表[/]");
                return null;
            }
            // 站点改版检测：ENG/UI 两段内联脚本是计算引擎的锚点，缺失就不要调 node 了
            if (!dbHtml.Contains("const ENG = (() =>", StringComparison.Ordinal)
                || !dbHtml.Contains("function soloOf(", StringComparison.Ordinal))
            {
                AnsiConsole.MarkupLine("[yellow]database.html 里找不到计算引擎标记（const ENG / soloOf），站点结构可能已变化，马身沿用预计算表[/]");
                return null;
            }

            var dir = Path.Combine(Path.GetTempPath(), "ebot-body-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var htmlPath = Path.Combine(dir, "database.html");
                var corePath = Path.Combine(dir, "dbCore.js");
                var simPath = Path.Combine(dir, "dbSim.js");
                var outPath = Path.Combine(dir, "body.json");
                await File.WriteAllTextAsync(htmlPath, dbHtml);
                await File.WriteAllTextAsync(corePath, coreSource);
                await File.WriteAllTextAsync(simPath, simSource);

                var psi = new ProcessStartInfo("node")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                // 用户全局的 NODE_OPTIONS/NODE_PATH（如 --loader ts-node/esm）会被子进程继承，
                // 导致 node 还没执行脚本就报 ERR_MODULE_NOT_FOUND；工具本身不依赖它们。
                psi.Environment.Remove("NODE_OPTIONS");
                psi.Environment.Remove("NODE_PATH");
                foreach (var arg in new[]
                {
                    tool, "--html", htmlPath, "--core", corePath, "--sim", simPath,
                    "--courses", string.Join(",", courseIds), "--out", outPath
                })
                    psi.ArgumentList.Add(arg);

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    AnsiConsole.MarkupLine("[yellow]无法启动 node，马身沿用站点预计算表[/]");
                    return null;
                }
                // 实时转发工具输出（每赛道一行进度），同时收集完整日志
                var stdoutLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var stderrText = new System.Text.StringBuilder();
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is null)
                        return;
                    stdoutLines.Enqueue(e.Data);
                    if (e.Data.StartsWith('[') || e.Data.StartsWith("courses=") || e.Data.StartsWith("ok:"))
                        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(e.Data)}[/]");
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is not null)
                        lock (stderrText) stderrText.AppendLine(e.Data);
                };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                await proc.WaitForExitAsync();
                proc.WaitForExit(); // 等异步输出投递完毕
                var stdout = string.Join(Environment.NewLine, stdoutLines);
                var stderr = stderrText.ToString();
                if (proc.ExitCode != 0 || !File.Exists(outPath))
                {
                    // 终端会截断长错误，完整 stderr 落盘再看
                    var logPath = Path.Combine(Path.GetTempPath(), "ebot-body-error.log");
                    await File.WriteAllTextAsync(logPath, string.Join(
                        Environment.NewLine,
                        $"exit={proc.ExitCode}",
                        $"node={NodeVersion()}",
                        "--- stdout ---", stdout,
                        "--- stderr ---", stderr));
                    AnsiConsole.MarkupLine($"[yellow]模拟器马身计算失败（{proc.ExitCode}），完整日志：{Markup.Escape(logPath)}[/]");
                    foreach (var line in stderr.Split('\n').Take(12))
                        AnsiConsole.MarkupLine($"[yellow]  {Markup.Escape(line.TrimEnd())}[/]");
                    return null;
                }
                AnsiConsole.MarkupLine($"[grey]{Markup.Escape(stdout.Trim())}[/]");
                return JObject.Parse(await File.ReadAllTextAsync(outPath));
            }
            catch (Exception e)
            {
                AnsiConsole.MarkupLine($"[yellow]模拟器马身计算不可用：{Markup.Escape(e.Message)}[/]");
                return null;
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ---------- 解析 ----------

        static JObject ParseEbd(string source, string key)
        {
            var marker = EbdMarker(key);
            var i = source.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0)
                throw new InvalidOperationException("脚本里没有 " + marker + " 标记");
            var start = i + marker.Length;
            var end = FindJsonEnd(source, start);
            if (end < 0)
                throw new InvalidOperationException("EBD[" + key + "] 的值不是完整的 JSON 对象");
            return JObject.Parse(source[start..(end + 1)]);
        }

        /// <summary>从 start 处的 '{' 起找配对的花括号，跳过字符串内的括号</summary>
        static int FindJsonEnd(string source, int start)
        {
            var depth = 0;
            var inString = false;
            var escape = false;
            for (var i = start; i < source.Length; i++)
            {
                var c = source[i];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (c == '\\') escape = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return i;
            }
            return -1;
        }

        static JObject ParseJsonp(string txt, string expectCid)
        {
            var i = txt.LastIndexOf(DbcMarker, StringComparison.Ordinal);
            if (i < 0)
                throw new InvalidOperationException("没有 window.__dbc( 标记");
            var rest = txt[(i + DbcMarker.Length)..];
            var comma = rest.IndexOf(',');
            if (comma < 0)
                throw new InvalidOperationException("JSONP 参数分隔符缺失");
            var cid = JsonConvert.DeserializeObject<string>(rest[..comma].Trim()) ?? string.Empty;
            if (cid != expectCid)
                throw new InvalidOperationException($"courseId 不匹配：文件内 {cid}，期望 {expectCid}");
            var body = Regex.Replace(rest[(comma + 1)..].Trim(), @"\)\s*;?\s*$", string.Empty);
            return JObject.Parse(body);
        }

        static List<string> FindScriptSrcs(string html)
            => Regex.Matches(html, @"<script[^>]*\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value)
                .ToList();

        static bool TryN36(string s, int divisor, out double value)
        {
            value = 0;
            if (string.IsNullOrEmpty(s) || !TryParse36(s, out var raw))
                return false;
            value = raw / (double)divisor;
            return true;
        }

        // Convert.ToInt32 只支持 2/8/10/16 进制，站点用 36 进制，这里自己解
        static bool TryParse36(string s, out long value)
        {
            value = 0;
            var negative = false;
            if (s.Length > 0 && (s[0] == '-' || s[0] == '+'))
            {
                negative = s[0] == '-';
                s = s[1..];
            }
            if (s.Length == 0)
                return false;
            foreach (var ch in s)
            {
                int digit = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'z' => ch - 'a' + 10,
                    >= 'A' and <= 'Z' => ch - 'A' + 10,
                    _ => -1
                };
                if (digit < 0)
                    return false;
                value = value * 36 + digit;
                if (value > int.MaxValue)
                    return false;
            }
            if (negative)
                value = -value;
            return true;
        }

        // ---------- 构建 ----------

        static JObject BuildCourseFactor(
            JObject sp, JObject shotData, Dictionary<string, long> refMap, Dictionary<string, string> seasons,
            string spSource, string version, List<string> keep, List<string> upCids, List<string> jjcCids)
        {
            var up = (JArray)sp["up"]!;
            var per = (JObject)sp["per"]!;
            var skillCount = ((JArray)sp["skills"]!).Count;
            if (skillCount == 0)
                throw new InvalidOperationException("spData.skills 为空，站点结构可能已变化");

            var missing = keep.Where(k => !per.ContainsKey(k)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException("需要生成档位的赛道缺少 per：" + string.Join(", ", missing));

            var courses = new JArray();
            foreach (var c in (JArray)sp["courses"]!)
                if (keep.Contains((string)c[0]!))
                    courses.Add(c.DeepClone());

            var perOut = new JObject();
            foreach (var k in keep)
                perOut[k] = per[k]!.DeepClone();

            var factors = new JObject();
            foreach (var p in ((JObject)shotData["fac"]!).Properties())
                factors[p.Name] = p.Value is JArray arr && arr.Count > 0 ? arr[0].DeepClone() : JValue.CreateNull();

            var upcoming = new JArray();
            foreach (var u in up)
            {
                var cid = (string)u[0]!;
                var item = new JObject
                {
                    ["courseId"] = cid,
                    ["meeting"] = u[1]?.DeepClone() ?? JValue.CreateNull(),
                    ["raceDate"] = u[2]?.DeepClone() ?? JValue.CreateNull(),
                    ["entryDate"] = u[3]?.DeepClone() ?? JValue.CreateNull(),
                    ["kind"] = u[4]?.DeepClone() ?? JValue.CreateNull(),
                    ["ref"] = refMap.TryGetValue(cid, out var r) ? (JToken)r : JValue.CreateNull()
                };
                upcoming.Add(item);
            }

            var meta = new JObject
            {
                ["schema"] = 1,
                ["kind"] = "skill_course_factor",
                ["sourceVersion"] = version,
                ["builtAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["sourceHash"] = Sha256Hex(spSource)[..16],
                ["upcoming"] = upcoming,
                ["tiers"] = new JObject
                {
                    ["upcoming"] = new JArray(upCids),
                    ["jjc"] = new JArray(jjcCids)
                },
                ["note"] = $"只含档位（per.t/k/r，{skillCount} 技能×4 跑法），覆盖当期大赛与竞技场；不含马身"
            };

            return new JObject
            {
                ["meta"] = meta,
                ["courses"] = courses,
                ["skills"] = sp["skills"]!.DeepClone(),
                ["per"] = perOut,
                ["gates"] = sp["gates"]!.DeepClone(),
                ["inhIds"] = shotData["inhIds"]!.DeepClone(),
                ["factors"] = factors,
                ["seasons"] = new JObject(seasons.Select(kv => new JProperty(kv.Key, kv.Value)))
            };
        }

        static async Task<JObject> BuildChampionMeetingAsync(
            HttpClient http, List<string> cids, JArray courses, string version,
            List<string> upCids, List<string> g1Cids,
            string dbHtml, string dbCoreSource, string dbSimSource)
        {
            var raws = new Dictionary<string, string>();
            var fetchedAt = new JObject();
            var missing = new List<string>();
            foreach (var cid in cids)
            {
                try
                {
                    raws[cid] = await FetchTextAsync(http, BaseUrl + "db/" + cid + ".js");
                    fetchedAt[cid] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                }
                catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // 海外/地方赛道站点没给马身预计算，跳过但记录
                    missing.Add(cid);
                }
            }
            if (missing.Count > 0)
                AnsiConsole.MarkupLine($"[yellow]站点没有这些赛道的马身数据（404），已跳过：{Markup.Escape(string.Join(", ", missing))}[/]");
            if (raws.Count == 0)
                throw new InvalidOperationException("所有赛道都取不到马身数据，站点结构可能已变化");

            // 只对站点真有马身数据的赛道跑模拟器，省掉 404 赛道的无效计算
            var availCids = cids.Where(c => raws.ContainsKey(c)).ToList();
            var simBody = await TryBuildSimulatorBodyAsync(availCids, dbHtml, dbCoreSource, dbSimSource);

            var body = new JObject();
            var score = new JObject();
            var range = new JObject();
            int? skillCount = null;

            foreach (var cid in availCids)
            {
                var db = ParseJsonp(raws[cid], cid);
                var ids = db.Properties().Select(p => p.Name).ToList();
                if (ids.Count < 500)
                    throw new InvalidOperationException($"{cid}: 技能数异常少（{ids.Count}），疑似抓到错误页面");
                if (skillCount is null)
                    skillCount = ids.Count;
                else if (skillCount != ids.Count)
                    throw new InvalidOperationException($"各赛道技能数不一致：{skillCount} vs {ids.Count}");

                var b = NewStyleSlots();
                var s = NewStyleSlots();
                var g = NewStyleSlots();

                foreach (var id in ids)
                {
                    if (db[id] is not JArray rec || rec.Count < 5)
                        throw new InvalidOperationException($"{cid}/{id}: 记录结构异常");

                    var sc = ((string?)rec[0] ?? string.Empty).Split(',');
                    var ln = ((string?)rec[1] ?? string.Empty).Split(',');
                    var rg = (string?)rec[2] ?? string.Empty;

                    if (sc.Length != 4 || ln.Length != 4)
                        throw new InvalidOperationException($"{cid}/{id}: 列数不是 4（评分 {sc.Length}、马身 {ln.Length}）");

                    for (int st = 0; st < 4; st++)
                    {
                        if (ln[st].Length > 0)
                        {
                            if (!TryN36(ln[st], 100, out var lv))
                                throw new InvalidOperationException($"{cid}/{id}/style{st}: 马身无法解码（{ln[st]}）");
                            ((JObject)b[st.ToString()]!)[id] = lv;
                        }
                        if (sc[st].Length > 0)
                        {
                            if (!TryN36(sc[st], 10, out var sv))
                                throw new InvalidOperationException($"{cid}/{id}/style{st}: 评分无法解码（{sc[st]}）");
                            ((JObject)s[st.ToString()]!)[id] = sv;
                        }
                    }

                    if (rg.Length == 0)
                        continue;
                    var parts = rg.Split(',');
                    if (parts.Length != 4)
                        throw new InvalidOperationException($"{cid}/{id}: 浮动列数不是 4");
                    for (int st = 0; st < 4; st++)
                    {
                        if (parts[st].Length == 0)
                            continue;
                        var lh = parts[st].Split(':');
                        if (lh.Length != 2 || !TryN36(lh[0], 100, out var lo) || !TryN36(lh[1], 100, out var hi))
                            throw new InvalidOperationException($"{cid}/{id}/style{st}: 浮动无法解码（{parts[st]}）");
                        ((JObject)g[st.ToString()]!)[id] = new JArray(lo, hi);
                    }
                }

                // 马身与浮动优先用模拟器口径；评分仍来自站点预计算表
                body[cid] = simBody?["body"]?[cid] is JObject simB ? simB : b;
                score[cid] = s;
                range[cid] = simBody?["range"]?[cid] is JObject simR ? simR : g;
            }

            if (simBody is not null)
                skillCount = (simBody["body"] as JObject)?.Properties().FirstOrDefault()?.Value?["0"] is JObject first
                    ? first.Count
                    : skillCount;

            var engineHash = "sha256:" + Sha256Hex(string.Join("\n", availCids.Select(c => raws[c])))[..32];

            var meta = new JObject
            {
                ["schema"] = 1,
                ["kind"] = "skill_champion_meeting",
                ["sourceVersion"] = version,
                ["engineHash"] = engineHash,
                ["builtAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["fetchedAt"] = fetchedAt,
                ["sourceUrls"] = new JArray(availCids.Select(c => (JToken)(BaseUrl + "db/" + c + ".js"))),
                ["courses"] = new JArray(availCids),
                ["missing"] = new JArray(missing),
                ["styles"] = new JArray(Styles),
                ["skillCount"] = skillCount,
                ["bodySource"] = simBody is null ? "periodic(db js)" : "simulator",
                ["panel"] = new JObject
                {
                    ["sp"] = 2200, ["po"] = 1700, ["gu"] = 1200, ["wi"] = 1600, ["st"] = "perCourse"
                },
                ["fixes"] = new JObject
                {
                    ["going"] = "良", ["mood"] = 0, ["moodLabel"] = "绝好调", ["dist"] = "S", ["grd"] = "A",
                    ["corr"] = "max", ["pdm"] = true, ["pdmRel"] = true, ["env"] = false, ["green"] = 0, ["gsk"] = false
                },
                ["unit"] = new JObject
                {
                    ["body"] = "马身", ["score"] = "站点评分", ["range"] = "马身浮动 [下限,上限]"
                },
                ["tiers"] = new JObject
                {
                    ["upcoming"] = new JArray(upCids),
                    ["g1"] = new JArray(g1Cids.Where(c => !upCids.Contains(c)))
                },
                ["encoding"] = "36进制：评分/10，马身/100，空串=NaN",
                ["zeroMeans"] = "该跑法下技能无收益或开不出来（站点口径）",
                ["note"] = "只含马身收益，覆盖当期大赛与往期大赛(G1)；不含竞技场；key 缺失=站点该赛道无此技能数据"
            };

            return new JObject
            {
                ["meta"] = meta,
                ["courses"] = new JArray(((JArray)courses).Where(c => availCids.Contains((string)c[0]!)).Select(c => c.DeepClone())),
                ["body"] = body,
                ["score"] = score,
                ["range"] = range
            };
        }

        static JObject NewStyleSlots()
        {
            var o = new JObject();
            for (int st = 0; st < 4; st++)
                o[st.ToString()] = new JObject();
            return o;
        }

        // ---------- 落盘与自检 ----------

        static void SaveBr(string path, JToken token)
        {
            var json = token.ToString(Formatting.None);
            File.WriteAllBytes(path, CompressBrotli(Encoding.UTF8.GetBytes(json)));
        }

        static byte[] CompressBrotli(byte[] input)
        {
            var buffer = new byte[BrotliEncoder.GetMaxCompressedLength(input.Length)];
            if (BrotliEncoder.TryCompress(input, buffer, out var written, 11, 22))
                return buffer[..written];
            return Brotli.Compress(input);
        }

        static JToken ReadBr(string path)
            => JToken.Parse(Encoding.UTF8.GetString(Brotli.Decompress(File.ReadAllBytes(path))));

        static void SelfCheck(string cfPath, string cmPath, List<string> cfCids, List<string> cmCids, int seasonCount)
        {
            var cf = ReadBr(cfPath);
            var per = (JObject)cf["per"]!;
            if (per.Count != cfCids.Count)
                throw new InvalidOperationException($"自检失败：per 数量 {per.Count} != 档位赛道数 {cfCids.Count}");
            // 技能会插在 skills 列表中间，长度按 skills.length 动态校验，不能写死技能数
            var nSkills = ((JArray)cf["skills"]!).Count;
            foreach (var cid in cfCids)
            {
                var slot = per[cid] as JObject
                    ?? throw new InvalidOperationException($"自检失败：{cid} 的 per 不是对象");
                var tLen = ((string?)slot["t"])?.Length ?? -1;
                var kLen = ((string?)slot["k"])?.Length ?? -1;
                var rLen = ((string?)slot["r"])?.Length ?? -1;
                if (tLen != nSkills * 4 || kLen != nSkills * 4 || rLen != nSkills * 8)
                    throw new InvalidOperationException(
                        $"自检失败：{cid} 的 per 长度不符（t {tLen}、k {kLen}、r {rLen}，技能数 {nSkills}，期望 t/k {nSkills * 4}、r {nSkills * 8}）");
            }

            // 赛季必须落进档位包，且至少一个季节技能能在档位技能表里找到
            var seasons = cf["seasons"] as JObject
                ?? throw new InvalidOperationException("自检失败：skill_course_factor 缺少 seasons");
            if (seasons.Count != seasonCount)
                throw new InvalidOperationException($"自检失败：seasons 数量 {seasons.Count} != {seasonCount}");
            var skillIds = ((JArray)cf["skills"]!).Select(x => (long)x[0]!).ToHashSet();
            var inTable = seasons.Properties().Count(p => long.TryParse(p.Name, out var sid) && skillIds.Contains(sid));
            if (inTable == 0)
                throw new InvalidOperationException("自检失败：seasons 里没有一个季节技能落在档位技能表内");

            var cm = ReadBr(cmPath);
            var body = (JObject)cm["body"]!;
            var bodyCids = body.Properties().Select(p => p.Name).ToList();
            if (bodyCids.Count == 0)
                throw new InvalidOperationException("自检失败：马身包没有赛道");
            // 模拟器口径下每赛道技能数可能不同，只要求每个跑法有足够数据
            foreach (var cid in bodyCids)
                for (int st = 0; st < 4; st++)
                {
                    var slot = body[cid]![st.ToString()] as JObject;
                    if (slot is null || slot.Count < 300)
                        throw new InvalidOperationException($"自检失败：{cid}/style{st} 马身数据不足（{slot?.Count ?? 0}）");
                }
        }

        static string NodeVersion()
        {
            try
            {
                var psi = new ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                return p is null ? "unknown" : p.StandardOutput.ReadToEnd().Trim();
            }
            catch { return "unavailable"; }
        }

        static string Sha256Hex(string text)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
