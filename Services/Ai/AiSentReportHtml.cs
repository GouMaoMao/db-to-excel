using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>把一次发送画成调用信息、占比条和默认收起的分类原文。</summary>
    /// <remarks>
    /// 服务商不返回每一段的 token。有整次输入 token 时按字数占比拆成整数，各段相加等于该数。
    /// 没有时用字数估算：汉字计 1，英文约 4 个字母计 1。页面不含脚本，原文只转义。
    /// 调用信息里的地址已经去掉密钥查询参数，不放请求头。
    /// </remarks>
    public static class AiSentReportHtml
    {
        private const string SystemColor = "#9aa0a6";
        private const string SkillColor = "#7b61c9";
        private const string DialectColor = "#3d9a5f";
        private const string TabColor = "#d4a017";
        private const string CitationColor = "#5c4d9a";
        private const string HistoryColor = "#3b6fd8";
        private const string QuestionColor = "#e07a2f";

        /// <summary>生成整页 HTML。</summary>
        /// <param name="sections">脱敏前的分类原文。可为空。</param>
        /// <param name="inputTokens">紧随这条用户消息的助手回复给出的输入 token。没有时为空。</param>
        /// <param name="call">这次调用的地址和模型。旧对话为空。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string Document(IList<AiSentSection> sections, int? inputTokens, AiSentCall call)
        {
            List<Slice> slices = Build(sections, inputTokens);
            StringBuilder body = new StringBuilder();
            body.Append("<section class=\"token-section\"><div class=\"section-heading\"><h2>")
                .Append(WebUtility.HtmlEncode(AppPresentation.AiSentTokenUsage))
                .Append("</h2><p class=\"note\">")
                .Append(WebUtility.HtmlEncode(Note(inputTokens)))
                .Append("</p></div><div class=\"bar\" role=\"img\" aria-label=\"")
                .Append(WebUtility.HtmlEncode(AppPresentation.AiSentBreakdown))
                .Append("\">");
            foreach (Slice slice in slices)
            {
                if (slice.Tokens <= 0) continue;
                body.Append("<i style=\"flex:").Append(slice.Tokens.ToString(CultureInfo.InvariantCulture));
                body.Append(" 1 0;background:").Append(slice.Color).Append("\"></i>");
            }

            body.Append("</div><div class=\"legend\">");
            foreach (Slice slice in slices)
            {
                if (slice.Weight <= 0) continue;
                body.Append("<span><i class=\"swatch\" style=\"background:").Append(slice.Color).Append("\"></i>")
                    .Append(WebUtility.HtmlEncode(slice.Title)).Append(" ")
                    .Append(WebUtility.HtmlEncode(Compact(slice.Tokens))).Append("</span>");
            }
            body.Append("</div><div class=\"verify\">")
                .Append(WebUtility.HtmlEncode(VerifyText(call)))
                .Append("</div></section><details class=\"raw-details\"><summary>")
                .Append(WebUtility.HtmlEncode(AppPresentation.AiSentRaw))
                .Append("</summary><pre class=\"raw\">");
            AppendRequestHtml(body, call, slices);
            body.Append("</pre></details>");
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">"
                + "<style>"
                + "body{font-family:\"Microsoft YaHei UI\",sans-serif;font-size:13px;line-height:1.5;margin:16px auto;max-width:900px;padding:0 8px;color:#222;background:#fff;}"
                + "h1,h2,p{margin:0;}h1{font-size:16px;font-weight:600;}h2{font-size:14px;font-weight:600;margin:0 0 10px;}"
                + ".section-heading{display:flex;align-items:baseline;justify-content:space-between;gap:12px;margin:0 0 10px;}"
                + ".facts{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px 18px;}"
                + ".fact{min-width:0;}.fact-wide{grid-column:1/-1;}.k{display:block;color:#777;font-size:11px;margin:0 0 2px;}"
                + ".v{display:block;overflow-wrap:anywhere;}.parameter-card pre{white-space:pre-wrap;overflow-wrap:anywhere;font-family:Consolas,\"Microsoft YaHei UI\",sans-serif;font-size:12px;line-height:1.45;background:#f5f6f7;border:1px solid #e6e8eb;border-radius:3px;padding:9px 10px;margin:0;}"
                + ".note{color:#777;font-size:12px;}.token-section{margin:16px 0 20px;}.token-section .section-heading{margin-bottom:8px;}"
                + ".bar{display:flex;height:8px;border-radius:4px;overflow:hidden;background:#eee;}.bar i{display:block;height:8px;min-width:2px;}"
                + ".legend{display:flex;flex-wrap:wrap;gap:5px 12px;margin-top:7px;color:#666;font-size:11px;}.legend span{display:inline-flex;align-items:center;gap:5px;}"
                + ".verify{margin-top:7px;color:#777;font-size:11px;overflow-wrap:anywhere;}"
                + ".swatch{width:8px;height:8px;border-radius:2px;flex:0 0 auto;}"
                + "details{border:1px solid #e5e7ea;border-radius:4px;margin:0 0 6px;background:#fff;}"
                + "summary{display:flex;align-items:center;gap:8px;padding:7px 9px;cursor:pointer;list-style:none;}"
                + "summary::-webkit-details-marker{display:none;}summary:before{content:\"›\";color:#777;font-size:17px;line-height:1;transform:rotate(0);}"
                + "details[open]>summary:before{transform:rotate(90deg);}.name{flex:1;}.count{color:#666;font-variant-numeric:tabular-nums;}"
                + ".detail-body{padding:0 10px 9px 25px;}.preface{color:#777;font-size:12px;margin:0 0 8px;}"
                + ".piece-title{font-weight:600;margin:8px 0 4px;}.raw{white-space:pre-wrap;overflow-wrap:anywhere;font-family:\"" + AppPresentation.AiDetailFontName + "\",Consolas,monospace;font-size:" + AppPresentation.AiDetailFontSize.ToString(CultureInfo.InvariantCulture) + "pt;background:#f6f7f8;border-radius:3px;padding:8px;margin:8px;}"
                + ".raw mark{background:transparent;font:inherit;}"
                + "@media(max-width:520px){body{margin:10px auto;padding:0 4px;}.facts{grid-template-columns:1fr;}.section-heading{align-items:flex-start;flex-direction:column;gap:2px;}}"
                + "</style></head><body>"
                + body
                + "</body></html>";
        }

        /// <summary>WebView2 不可用时的纯文本。分段和条形图说明与 HTML 一致。</summary>
        /// <param name="sections">脱敏前的分类原文。可为空。</param>
        /// <param name="inputTokens">紧随这条用户消息的助手回复给出的输入 token。没有时为空。</param>
        /// <param name="call">这次调用的地址和模型。旧对话为空。</param>
        /// <returns>多行文本。</returns>
        public static string Plain(IList<AiSentSection> sections, int? inputTokens, AiSentCall call)
        {
            List<Slice> slices = Build(sections, inputTokens);
            StringBuilder text = new StringBuilder();
            text.AppendLine(AppPresentation.AiSentTokenUsage);
            text.AppendLine(Note(inputTokens));
            foreach (Slice slice in slices)
            {
                if (slice.Weight <= 0) continue;
                text.Append("  ").Append(slice.Title).Append("  ").AppendLine(CountText(slice));
            }

            text.AppendLine();
            text.AppendLine(VerifyText(call));
            text.AppendLine();
            text.AppendLine(AppPresentation.AiSentRaw + "：");
            text.AppendLine(RawRequest(call));
            return text.ToString().TrimEnd();
        }

        /// <summary>生成独立响应详情页。</summary>
        /// <param name="call">这次调用保存的脱敏响应快照。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string ResponseDocument(AiSentCall call)
        {
            StringBuilder body = new StringBuilder();
            body.Append("<details class=\"raw-details\" open><summary>")
                .Append(WebUtility.HtmlEncode(AppPresentation.AiResponseRaw))
                .Append("</summary><pre class=\"raw\">")
                .Append(WebUtility.HtmlEncode(RawResponse(call)))
                .Append("</pre></details>");
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">"
                + "<style>body{font-family:\"Microsoft YaHei UI\",sans-serif;font-size:13px;line-height:1.5;margin:16px auto;max-width:900px;padding:0 8px;color:#222;background:#fff;}"
                + "details{border:1px solid #e5e7ea;border-radius:4px;}summary{padding:8px 10px;cursor:pointer;font-weight:600;}"
                + ".raw{white-space:pre-wrap;overflow-wrap:anywhere;font-family:\"" + AppPresentation.AiDetailFontName + "\",Consolas,monospace;font-size:"
                + AppPresentation.AiDetailFontSize.ToString(CultureInfo.InvariantCulture) + "pt;background:#f6f7f8;padding:8px;margin:8px;}</style>"
                + "</head><body>" + body + "</body></html>";
        }

        /// <summary>生成 WebView2 不可用时的响应详情文本。</summary>
        /// <param name="call">这次调用保存的脱敏响应快照。</param>
        /// <returns>状态、响应头和完整正文。</returns>
        public static string ResponsePlain(AiSentCall call)
        {
            return RawResponse(call);
        }

        /// <summary>地址前面加上 POST，标明这次发出的方法。</summary>
        private static string PostUrl(AiSentCall call)
        {
            return string.Format(CultureInfo.InvariantCulture, AppPresentation.AiSentPostUrl, call.Url ?? string.Empty);
        }

        private static void AppendRequestHtml(StringBuilder body, AiSentCall call, IList<Slice> slices)
        {
            if (call == null || string.IsNullOrEmpty(call.RequestBody))
            {
                body.Append(WebUtility.HtmlEncode(AppPresentation.AiSentMissingRaw));
                return;
            }

            body.Append(WebUtility.HtmlEncode(PostUrl(call))).Append("\r\n");
            body.Append(WebUtility.HtmlEncode(call.RequestHeaders ?? string.Empty));
            if (!string.IsNullOrEmpty(call.RequestHeaders))
                body.Append("\r\n");
            body.Append("\r\n");
            AppendColoredJson(body, call.RequestBody, slices, call.Protocol);
        }

        private static string RawRequest(AiSentCall call)
        {
            if (call == null || string.IsNullOrEmpty(call.RequestBody))
                return AppPresentation.AiSentMissingRaw;
            return PostUrl(call)
                + Environment.NewLine
                + (call.RequestHeaders ?? string.Empty)
                + Environment.NewLine
                + Environment.NewLine
                + call.RequestBody;
        }

        private static string RawResponse(AiSentCall call)
        {
            if (call == null
                || (string.IsNullOrEmpty(call.ResponseHeaders)
                    && string.IsNullOrEmpty(call.ResponseBody)
                    && string.IsNullOrEmpty(call.Failure)
                    && !call.HttpStatus.HasValue
                    && string.IsNullOrWhiteSpace(call.Stage)))
                return AppPresentation.AiResponseMissing;
            StringBuilder text = new StringBuilder();
            text.Append("HTTP ").Append(call.HttpStatus.HasValue
                    ? call.HttpStatus.Value.ToString(CultureInfo.InvariantCulture)
                    : AppPresentation.AiSentPendingResponse)
                .AppendLine();
            if (call.ElapsedMs.HasValue)
                text.Append("耗时: ").Append(call.ElapsedMs.Value.ToString("#,0", CultureInfo.InvariantCulture)).AppendLine(" 毫秒");
            if (!string.IsNullOrWhiteSpace(call.Stage))
                text.Append("阶段: ").AppendLine(call.Stage);
            if (!string.IsNullOrEmpty(call.ResponseHeaders))
                text.AppendLine(call.ResponseHeaders);
            if (!string.IsNullOrEmpty(call.ResponseBody))
            {
                text.AppendLine();
                text.Append(call.ResponseBody);
            }
            if (!string.IsNullOrWhiteSpace(call.Failure))
            {
                if (text.Length > 0)
                    text.AppendLine().AppendLine();
                text.Append("错误: ").Append(call.Failure);
            }

            return text.ToString().TrimEnd();
        }

        private static string VerifyText(AiSentCall call)
        {
            if (call == null) return AppPresentation.AiSentMissingRaw;
            StringBuilder text = new StringBuilder();
            text.Append("SHA-256: ").Append(string.IsNullOrWhiteSpace(call.RequestSha256) ? AppPresentation.AiSentEmpty : call.RequestSha256);
            text.Append("    ").Append("字节: ").Append(call.RequestBytes.ToString("#,0", CultureInfo.InvariantCulture));
            if (call.ElapsedMs.HasValue)
                text.Append("    耗时: ").Append(call.ElapsedMs.Value.ToString("#,0", CultureInfo.InvariantCulture)).Append(" 毫秒");
            if (!string.IsNullOrWhiteSpace(call.Stage))
                text.Append("    阶段: ").Append(call.Stage);
            return text.ToString();
        }

        private static void AppendColoredJson(StringBuilder output, string json, IList<Slice> slices, string protocol)
        {
            List<ColorRange> ranges = ColorRanges(json, slices, protocol);
            if (ranges.Count == 0)
            {
                output.Append(WebUtility.HtmlEncode(json));
                return;
            }

            int cursor = 0;
            foreach (ColorRange range in ranges)
            {
                if (range.Start < cursor) continue;
                output.Append(WebUtility.HtmlEncode(json.Substring(cursor, range.Start - cursor)));
                output.Append("<mark style=\"color:").Append(range.Color).Append("\" title=\"")
                    .Append(WebUtility.HtmlEncode(range.Title)).Append("\">")
                    .Append(WebUtility.HtmlEncode(json.Substring(range.Start, range.Length)))
                    .Append("</mark>");
                cursor = range.Start + range.Length;
            }

            output.Append(WebUtility.HtmlEncode(json.Substring(cursor)));
        }

        private static List<ColorRange> ColorRanges(string json, IList<Slice> slices, string protocol)
        {
            List<ColorRange> ranges = new List<ColorRange>();
            System.Web.Script.Serialization.JavaScriptSerializer serializer =
                new System.Web.Script.Serialization.JavaScriptSerializer();
            foreach (Slice slice in slices)
            {
                foreach (Piece piece in slice.Pieces)
                {
                    if (string.IsNullOrEmpty(piece.Body)) continue;
                    string quoted = serializer.Serialize(piece.Body);
                    string escaped = quoted.Length >= 2 ? quoted.Substring(1, quoted.Length - 2) : string.Empty;
                    if (escaped.Length == 0) continue;
                    int cursor = 0;
                    while (cursor < json.Length)
                    {
                        int found = json.IndexOf(escaped, cursor, StringComparison.Ordinal);
                        if (found < 0) break;
                        ranges.Add(new ColorRange
                        {
                            Start = found,
                            Length = escaped.Length,
                            Color = slice.Color,
                            Title = slice.Title + "；JSON 路径：" + JsonPath(protocol, slice.Kind)
                        });
                        cursor = found + escaped.Length;
                    }
                }
            }

            ranges.Sort((left, right) => left.Start != right.Start ? left.Start.CompareTo(right.Start) : left.Length.CompareTo(right.Length));
            return ranges;
        }

        private static string JsonPath(string protocol, string kind)
        {
            bool gemini = string.Equals(protocol, "gemini", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(kind, AiSentSection.System, StringComparison.Ordinal)
                || string.Equals(kind, AiSentSection.Skill, StringComparison.Ordinal))
            {
                if (gemini) return "systemInstruction.parts[].text";
                if (string.Equals(protocol, "claude", StringComparison.OrdinalIgnoreCase))
                    return "system";
                return "messages[].content（role=system）";
            }

            if (string.Equals(kind, AiSentSection.History, StringComparison.Ordinal))
                return gemini ? "contents[].parts[].text（历史消息）" : "messages[].content（历史消息）";
            return gemini ? "contents[last].parts[].text" : "messages[last].content";
        }

        private static string Note(int? inputTokens)
        {
            if (!inputTokens.HasValue)
                return AppPresentation.AiSentEstimateNote;
            int total = inputTokens.Value < 0 ? 0 : inputTokens.Value;
            return string.Format(
                CultureInfo.InvariantCulture,
                AppPresentation.AiSentShareNote,
                total.ToString("#,0", CultureInfo.InvariantCulture));
        }

        private static string CountText(Slice slice)
        {
            return slice.Weight == 0 ? AppPresentation.AiSentEmpty : Compact(slice.Tokens);
        }

        /// <summary>一千及以上写成 1.7K，更小的写成整数。</summary>
        private static string Compact(int value)
        {
            if (value < 0) value = 0;
            if (value < 1000) return value.ToString(CultureInfo.InvariantCulture);
            return (value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K";
        }

        private static List<Slice> Build(IList<AiSentSection> sections, int? inputTokens)
        {
            List<Slice> slices = new List<Slice>
            {
                Make(AppPresentation.AiSentSystem, AiSentSection.System, SystemColor, OfKind(sections, AiSentSection.System)),
                Make(AppPresentation.AiSentSkill, AiSentSection.Skill, SkillColor, OfKind(sections, AiSentSection.Skill)),
                Make(AppPresentation.AiSentDialect, AiSentSection.Dialect, DialectColor, OfKind(sections, AiSentSection.Dialect)),
                Make(AppPresentation.AiSentTab, AiSentSection.Tab, TabColor, OfKind(sections, AiSentSection.Tab)),
                Make(AppPresentation.AiSentCitation, AiSentSection.Citation, CitationColor, OfKind(sections, AiSentSection.Citation)),
                Make(AppPresentation.AiSentHistory, AiSentSection.History, HistoryColor, OfKind(sections, AiSentSection.History)),
                Make(AppPresentation.AiSentQuestion, AiSentSection.Question, QuestionColor, OfKind(sections, AiSentSection.Question))
            };
            AssignTokens(slices, inputTokens);
            return slices;
        }

        private static Slice Make(string title, string kind, string color, List<Piece> pieces)
        {
            Slice slice = new Slice
            {
                Title = title,
                Kind = kind,
                Color = color,
                Pieces = pieces
            };
            int weight = 0;
            foreach (Piece piece in pieces)
                weight += Estimate(piece.Body);
            slice.Weight = weight;
            return slice;
        }

        private static List<Piece> OfKind(IList<AiSentSection> sections, string kind)
        {
            List<Piece> pieces = new List<Piece>();
            if (sections == null) return pieces;
            foreach (AiSentSection section in sections)
            {
                if (section == null || !string.Equals(section.Kind, kind, StringComparison.Ordinal)) continue;
                pieces.Add(new Piece { Title = section.Title ?? string.Empty, Body = section.Body ?? string.Empty });
            }

            return pieces;
        }

        /// <summary>汉字计 1，其余非空白约 4 个计 1。空白不计。</summary>
        private static int Estimate(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int ascii = 0;
            int tokens = 0;
            for (int index = 0; index < text.Length; index++)
            {
                char current = text[index];
                if (char.IsWhiteSpace(current)) continue;
                if (current <= 127) ascii++;
                else tokens++;
            }

            return tokens + (ascii + 3) / 4;
        }

        private static void AssignTokens(List<Slice> slices, int? inputTokens)
        {
            int weight = 0;
            foreach (Slice slice in slices)
                weight += slice.Weight;
            if (!inputTokens.HasValue)
            {
                foreach (Slice slice in slices)
                    slice.Tokens = slice.Weight;
                return;
            }

            int total = inputTokens.Value < 0 ? 0 : inputTokens.Value;
            if (weight == 0 || total == 0)
            {
                foreach (Slice slice in slices)
                    slice.Tokens = 0;
                return;
            }

            double[] fraction = new double[slices.Count];
            int assigned = 0;
            for (int index = 0; index < slices.Count; index++)
            {
                double exact = (double)slices[index].Weight * total / weight;
                int floor = (int)Math.Floor(exact);
                slices[index].Tokens = floor;
                fraction[index] = exact - floor;
                assigned += floor;
            }

            int left = total - assigned;
            int cursor = 0;
            while (left > 0)
            {
                int best = -1;
                for (int index = 0; index < slices.Count; index++)
                {
                    if (fraction[index] <= 0) continue;
                    if (best < 0 || fraction[index] > fraction[best])
                        best = index;
                }

                if (best < 0)
                {
                    slices[cursor % slices.Count].Tokens++;
                    cursor++;
                }
                else
                {
                    slices[best].Tokens++;
                    fraction[best] = 0;
                }

                left--;
            }
        }

        private sealed class Slice
        {
            public string Title;
            public string Kind;
            public string Color;
            public List<Piece> Pieces;
            public int Weight;
            public int Tokens;
        }

        /// <summary>一次待着色的 JSON 字符范围及其共享分类颜色。</summary>
        private sealed class ColorRange
        {
            public int Start;
            public int Length;
            public string Color;
            public string Title;
        }

        private sealed class Piece
        {
            public string Title;
            public string Body;
        }
    }
}
