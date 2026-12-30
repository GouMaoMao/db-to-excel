using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using DB2Sheet.Models;
using Markdig;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>把一条对话画成不含模型脚本的 HTML，供 WebView2 显示。</summary>
    /// <remarks>
    /// 助手气泡在左、浅灰，用户气泡在右、浅蓝。用户原文只做转义。助手回复用 Markdown 排版，原始 HTML 不进入页面。
    /// 页面末尾有一段只负责滚到底部的脚本，模型正文里的脚本标签会变成文字。
    /// </remarks>
    public static class AiTranscriptHtml
    {
        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .DisableHtml()
            .Build();
        private static readonly string CopyIcon = LoadEmbeddedIcon("DB2Sheet.Resources.icon_copy.png");
        private static readonly string CompareIcon = LoadEmbeddedIcon("DB2Sheet.Resources.icon_compare.png");
        private static readonly HashSet<string> SqlLanguages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sql", "tsql", "mysql", "postgresql", "pgsql", "plsql", "sqlite", "hive", "odps", "sparksql", "duckdb"
        };
        private static readonly System.Text.RegularExpressions.Regex SqlStartRegex = new System.Text.RegularExpressions.Regex(
            @"^\s*(?:--|\/\*|select\b|with\b|show\b|describe\b|desc\b|set\b)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        private static readonly System.Text.RegularExpressions.Regex CodeClassRegex = new System.Text.RegularExpressions.Regex(
            "<code\\b[^>]*\\bclass\\s*=\\s*\"([^\"]*)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>生成整页 HTML，两类历史记录统一在用户气泡下方展示精简调用元信息，默认允许 SQL 对比入口。</summary>
        /// <param name="messages">已经落盘的往来。可为空。</param>
        /// <param name="pendingUser">尚未落盘、正在等待回复的问题。为空表示没有。带发送原文时气泡下有链接。</param>
        /// <param name="waiting">为 true 时在刚发出的问题下面显示助手位的三个圆点。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string Document(IList<AiChatTurn> messages, AiChatTurn pendingUser, bool waiting)
        {
            return Document(messages, pendingUser, waiting, true);
        }

        /// <summary>生成整页 HTML，两类历史记录统一在用户气泡下方展示精简调用元信息。</summary>
        /// <param name="messages">已经落盘的往来。可为空。</param>
        /// <param name="pendingUser">尚未落盘、正在等待回复的问题。为空表示没有。带发送原文时气泡下有链接。</param>
        /// <param name="waiting">为 true 时在刚发出的问题下面显示助手位的三个圆点。</param>
        /// <param name="allowSqlCompare">为 true 时在助手消息的 SQL 代码块右上角渲染「对比」图标按钮；只读「其他」记录传 false。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string Document(IList<AiChatTurn> messages, AiChatTurn pendingUser, bool waiting, bool allowSqlCompare)
        {
            return Document(messages, pendingUser, waiting, allowSqlCompare, null);
        }

        /// <summary>生成整页 HTML，支持从内存 Base64 或本地图片缓存目录渲染用户气泡缩略图。</summary>
        /// <param name="messages">已经落盘的往来。可为空。</param>
        /// <param name="pendingUser">尚未落盘、正在等待回复的问题。为空表示没有。带发送原文时气泡下有链接。</param>
        /// <param name="waiting">为 true 时在刚发出的问题下面显示助手位的三个圆点。</param>
        /// <param name="allowSqlCompare">为 true 时在助手消息的 SQL 代码块右上角渲染「对比」图标按钮；只读「其他」记录传 false。</param>
        /// <param name="imagesDirectory">图片缓存目录；可为空。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string Document(IList<AiChatTurn> messages, AiChatTurn pendingUser, bool waiting, bool allowSqlCompare, string imagesDirectory)
        {
            StringBuilder body = new StringBuilder();
            if (messages != null)
            {
                for (int index = 0; index < messages.Count; index++)
                {
                    AiChatTurn turn = messages[index];
                    if (turn == null) continue;
                    bool assistant = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase);
                    AiSentCall response = index > 0 && assistant && messages[index - 1] != null
                        ? messages[index - 1].Call
                        : null;
                    AiChatTurn pairedAssistant = !assistant
                        && index + 1 < messages.Count
                        && messages[index + 1] != null
                        && string.Equals(messages[index + 1].Role, "assistant", StringComparison.OrdinalIgnoreCase)
                            ? messages[index + 1]
                            : null;
                    AppendTurn(body, turn, index, response, pairedAssistant, allowSqlCompare, imagesDirectory);
                }
            }

            if (pendingUser != null && (!string.IsNullOrEmpty(pendingUser.Text) || (pendingUser.Images != null && pendingUser.Images.Count > 0)))
                AppendTurn(body, pendingUser, -1, null, null, false, imagesDirectory);
            if (waiting)
            {
                body.Append("<div class=\"turn assistant\"><div class=\"bubble\">");
                body.Append("<div class=\"typing\"><span></span><span></span><span></span></div>");
                body.Append("</div></div>");
            }

            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; script-src 'unsafe-inline'\">"
                + "<style>"
                + "body{font-family:\"Microsoft YaHei UI\",sans-serif;font-size:12px;line-height:1.4;margin:8px;color:#222;background:#fff;}"
                + ".turn{display:flex;margin:6px 0;}"
                + ".turn.assistant{justify-content:flex-start;}"
                + ".turn.user{justify-content:flex-end;}"
                + ".stack{max-width:85%;min-width:0;}"
                + ".bubble{padding:6px 10px;border-radius:12px;box-sizing:border-box;}"
                + ".meta{display:block;margin-top:4px;font-size:10px;line-height:1.4;color:#888;text-decoration:none;}"
                + ".turn.user .meta{text-align:right;}"
                + "a.meta:hover{text-decoration:underline;}"
                + ".turn.assistant .bubble{background:#f3f3f3;}"
                + ".turn.assistant.error .bubble{background:#fdf2f2;border:1px solid #f3c4c4;color:#a4262c;}"
                + ".turn.user .bubble{background:#e7f0fe;white-space:pre-wrap;}"
                + ".turn-images{display:flex;flex-wrap:wrap;gap:6px;margin-bottom:6px;}"
                + ".turn-images.only{margin-bottom:0;}"
                + ".turn-image{max-width:160px;max-height:110px;border-radius:6px;border:1px solid rgba(0,0,0,0.08);object-fit:cover;display:block;background:#fff;}"
                + ".turn-image-link{display:inline-block;line-height:0;cursor:pointer;}"
                + ".turn-image:hover{opacity:0.9;}"
                + ".turn-image-missing{display:inline-block;padding:3px 6px;border-radius:4px;background:rgba(0,0,0,0.06);color:#666;font-size:11px;}"
                + ".meta.turn-info{color:#666;}"
                + ".bubble p{margin:0 0 6px;}"
                + ".bubble p:last-child{margin-bottom:0;}"
                + "pre,code{font-family:Consolas,monospace;font-size:11px;}"
                + "pre{padding:8px;overflow:auto;}"
                + "code{padding:0 3px;}"
                + ".codebox{margin:6px 0;border:1px solid #dfe3e8;border-radius:6px;background:#fff;overflow:hidden;}"
                + ".codebox pre{margin:0;padding:8px 10px;overflow:auto;background:#fff;}"
                + ".code-toolbar{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:4px 6px 4px 10px;background:#f7f8fa;border-bottom:1px solid #e6e9ed;min-height:28px;box-sizing:border-box;}"
                + ".code-lang{font:10.5px Consolas,monospace;color:#6e7781;text-transform:lowercase;user-select:none;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;}"
                + ".code-actions{display:flex;align-items:center;gap:6px;flex-shrink:0;}"
                + ".code-btn{display:inline-flex;align-items:center;gap:4px;height:22px;padding:0 8px;border:1px solid #d0d7de;border-radius:4px;background:#fff;color:#24292f;font:11px \"Microsoft YaHei UI\",sans-serif;line-height:1;cursor:pointer;text-decoration:none;box-shadow:0 1px 0 rgba(27,31,36,0.04);box-sizing:border-box;user-select:none;-webkit-user-select:none;transition:background-color .12s ease,border-color .12s ease,color .12s ease,box-shadow .12s ease,transform .06s ease;}"
                + ".code-btn:hover{background:#eef2f6;border-color:#aeb8c4;box-shadow:0 1px 2px rgba(27,31,36,0.08);}"
                + ".code-btn:active{background:#dfe5ec;border-color:#9aa4b2;box-shadow:inset 0 1px 2px rgba(27,31,36,0.12);transform:translateY(1px);}"
                + ".code-btn:focus-visible{outline:2px solid #0969da;outline-offset:1px;}"
                + ".code-btn.compare:hover{background:#edf4ff;border-color:#7aa7f9;color:#0b57d0;}"
                + ".code-btn.compare:active{background:#dce9ff;border-color:#5b93f6;color:#0842a0;}"
                + ".code-btn.is-copied,.code-btn.is-copied:hover{background:#e6ffec;border-color:#7bc98d;color:#116329;}"
                + ".code-btn.is-copy-failed,.code-btn.is-copy-failed:hover{background:#ffebe9;border-color:#f0a8a3;color:#a4262c;}"
                + ".code-btn img{width:13px;height:13px;display:block;flex-shrink:0;pointer-events:none;-webkit-user-drag:none;}"
                + ".code-btn .btn-label{pointer-events:none;white-space:nowrap;}"
                + ".turn.assistant pre,.turn.assistant code{background:#fff;}"
                + "pre code{background:transparent;padding:0;}"
                + "table{border-collapse:collapse;}"
                + "td,th{border:1px solid #ccc;padding:4px 8px;}"
                + "blockquote{border-left:3px solid #ccc;margin-left:0;padding-left:8px;color:#444;}"
                + ".typing span{display:inline-block;width:6px;height:6px;margin-right:4px;border-radius:50%;background:#888;animation:blink 1.2s infinite ease-in-out;}"
                + ".typing span:nth-child(2){animation-delay:.2s;}"
                + ".typing span:nth-child(3){animation-delay:.4s;}"
                + "@keyframes blink{0%,80%,100%{opacity:.2}40%{opacity:1}}"
                + "</style></head><body>"
                + body
                + CopyScript()
                + "</body></html>";
        }

        /// <summary>页面脚本：按下鼠标时通知宿主收起下拉；复制按钮原位切换成功或失败状态，约 1.5 秒后恢复，不弹出窗体。</summary>
        /// <returns>含滚动到底部的脚本标签。</returns>
        private static string CopyScript()
        {
            return "<script>"
                + "document.addEventListener('pointerdown',function(){if(window.chrome&&chrome.webview)chrome.webview.postMessage('pointerdown');},true);"
                + "document.addEventListener('click',function(e){"
                + "var node=e.target;while(node&&(!node.classList||!node.classList.contains('copy')))node=node.parentNode;"
                + "if(!node)return;var box=node;while(box&&(!box.classList||!box.classList.contains('codebox')))box=box.parentNode;"
                + "var pre=box?box.querySelector('pre'):null;if(!pre)return;"
                + "var area=document.createElement('textarea');area.value=pre.innerText;"
                + "document.body.appendChild(area);area.select();var copied=false;"
                + "try{copied=document.execCommand('copy');}catch(err){copied=false;}"
                + "document.body.removeChild(area);"
                + "var label=node.querySelector('.btn-label')||node;"
                + "node.classList.remove('is-copied','is-copy-failed');"
                + "node.classList.add(copied?'is-copied':'is-copy-failed');"
                + "label.textContent=copied?'" + Js(AppPresentation.AiCodeCopied) + "':'" + Js(AppPresentation.AiCodeCopyFailed) + "';"
                + "if(node._resetTimer)clearTimeout(node._resetTimer);"
                + "node._resetTimer=setTimeout(function(){node.classList.remove('is-copied','is-copy-failed');label.textContent='复制';},1500);"
                + "});"
                + "window.scrollTo(0,document.body.scrollHeight);</script>";
        }

        /// <summary>放进脚本字符串。只转义会截断引号的字符。</summary>
        /// <param name="text">界面文案。</param>
        /// <returns>可夹在单引号里的文字。</returns>
        private static string Js(string text)
        {
            return (text ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", string.Empty).Replace("\n", "\\n");
        }

        /// <summary>把助手回复转成 HTML 片段。供测试核对表格、代码和脚本转义。</summary>
        /// <param name="markdown">模型返回的原文。</param>
        /// <returns>片段。脚本标签以文字形式出现。</returns>
        public static string AssistantFragment(string markdown)
        {
            return Markdown.ToHtml(markdown ?? string.Empty, Pipeline);
        }

        /// <summary>生成 Skill 预览页。只渲染 Markdown，禁止脚本及外部资源。</summary>
        /// <param name="markdown">含可选 YAML front matter 的完整原文。</param>
        /// <returns>可交给 WebView2 的完整文档。</returns>
        public static string SkillPreviewDocument(string markdown)
        {
            string fragment = AssistantFragment(RemoveSkillFrontMatter(markdown));
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\">"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src 'none';\">"
                + "<style>"
                + "body{font-family:\"Microsoft YaHei UI\",sans-serif;font-size:12px;line-height:1.5;margin:8px;"
                + "color:#222;background:#fff;overflow-wrap:anywhere;}"
                + "p{margin:0 0 8px;}p:last-child{margin-bottom:0;}"
                + "pre,code{font-family:Consolas,monospace;font-size:11px;}"
                + "pre{padding:8px;overflow:auto;background:#f3f3f3;}"
                + "code{padding:0 3px;background:#f3f3f3;}"
                + "pre code{padding:0;background:transparent;}"
                + "table{border-collapse:collapse;}td,th{border:1px solid #ccc;padding:4px 8px;}"
                + "blockquote{border-left:3px solid #ccc;margin-left:0;padding-left:8px;color:#444;}"
                + "a{color:#225a9f;}img{max-width:100%;}"
                + "</style></head><body>" + fragment + "</body></html>";
        }

        /// <summary>移除文件最开头完整闭合的 YAML front matter，不改变未闭合内容和普通分隔线。</summary>
        /// <param name="markdown">Skill 完整原文。</param>
        /// <returns>用于预览的正文；原文保存及发送路径不会调用此方法。</returns>
        internal static string RemoveSkillFrontMatter(string markdown)
        {
            string text = markdown ?? string.Empty;
            bool bom = text.Length > 0 && text[0] == '\uFEFF';
            int offset = bom ? 1 : 0;
            if (text.Substring(offset).StartsWith("---", StringComparison.Ordinal))
            {
                int firstEnd = text.IndexOf('\n', offset);
                if (firstEnd >= 0 && text.Substring(offset, firstEnd - offset).TrimEnd('\r').Length == 3)
                {
                    int cursor = firstEnd + 1;
                    while (cursor <= text.Length)
                    {
                        int lineEnd = text.IndexOf('\n', cursor);
                        int end = lineEnd < 0 ? text.Length : lineEnd;
                        if (text.Substring(cursor, end - cursor).TrimEnd('\r') == "---")
                            return lineEnd < 0 ? string.Empty : text.Substring(lineEnd + 1);
                        if (lineEnd < 0) break;
                        cursor = lineEnd + 1;
                    }
                }
            }

            return text;
        }

        /// <summary>按与气泡渲染相同的规则提取助手回复中第 <paramref name="codeIndex"/> 个代码块原文。</summary>
        /// <param name="assistantMarkdown">助手原始 Markdown 文本。</param>
        /// <param name="codeIndex">代码块在消息中的 0 基顺序索引。</param>
        /// <param name="code">成功时返回解码并统一为 CRLF 的代码正文；失败为空串。</param>
        /// <returns>成功定位并提取代码块时为 true。</returns>
        public static bool TryExtractCodeBlock(string assistantMarkdown, int codeIndex, out string code)
        {
            code = string.Empty;
            if (codeIndex < 0 || string.IsNullOrEmpty(assistantMarkdown)) return false;
            string html = AssistantFragment(assistantMarkdown);
            int current = 0;
            int cursor = 0;
            while (cursor < html.Length)
            {
                int open = html.IndexOf("<pre", cursor, StringComparison.OrdinalIgnoreCase);
                if (open < 0) return false;
                int openEnd = html.IndexOf('>', open);
                int close = openEnd < 0 ? -1 : html.IndexOf("</pre>", openEnd, StringComparison.OrdinalIgnoreCase);
                if (openEnd < 0 || close < 0) return false;

                if (current == codeIndex)
                {
                    string preBlock = html.Substring(open, close + "</pre>".Length - open);
                    string raw = ExtractDecodedCodeBody(preBlock);
                    if (raw.EndsWith("\r\n", StringComparison.Ordinal))
                        raw = raw.Substring(0, raw.Length - 2);
                    else if (raw.EndsWith("\n", StringComparison.Ordinal))
                        raw = raw.Substring(0, raw.Length - 1);
                    code = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
                    return true;
                }

                current++;
                cursor = close + "</pre>".Length;
            }

            return false;
        }

        private static string DecorateCode(string html, int turnIndex, bool allowSqlCompare)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;
            StringBuilder builder = new StringBuilder();
            int cursor = 0;
            int codeIndex = 0;
            while (cursor < html.Length)
            {
                int open = html.IndexOf("<pre", cursor, StringComparison.OrdinalIgnoreCase);
                if (open < 0)
                {
                    builder.Append(html, cursor, html.Length - cursor);
                    break;
                }

                int openEnd = html.IndexOf('>', open);
                int close = openEnd < 0 ? -1 : html.IndexOf("</pre>", openEnd, StringComparison.OrdinalIgnoreCase);
                if (openEnd < 0 || close < 0)
                {
                    builder.Append(html, cursor, html.Length - cursor);
                    break;
                }

                int preLength = close + "</pre>".Length - open;
                string preBlock = html.Substring(open, preLength);
                string langLabel = ExtractLanguageLabel(preBlock);
                builder.Append(html, cursor, open - cursor);
                builder.Append("<div class=\"codebox\"><div class=\"code-toolbar\"><span class=\"code-lang\">")
                    .Append(WebUtility.HtmlEncode(langLabel))
                    .Append("</span><div class=\"code-actions\">");
                if (allowSqlCompare && turnIndex >= 0 && IsSqlCodeBlock(preBlock))
                {
                    string href = "https://db2sheet.invalid/compare/"
                        + turnIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + "/"
                        + codeIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    builder.Append("<a class=\"code-btn code-action compare\" draggable=\"false\" href=\"").Append(href).Append("\" title=\"")
                        .Append(TipAttribute(AppPresentation.AiCodeCompareTip)).Append("\">");
                    if (CompareIcon.Length > 0)
                        builder.Append("<img alt=\"对比\" src=\"data:image/png;base64,").Append(CompareIcon).Append("\">");
                    builder.Append("<span class=\"btn-label\">对比</span></a>");
                }

                builder.Append("<button type=\"button\" class=\"code-btn copy\" title=\"复制\">");
                if (CopyIcon.Length > 0)
                    builder.Append("<img alt=\"复制\" src=\"data:image/png;base64,").Append(CopyIcon).Append("\">");
                builder.Append("<span class=\"btn-label\">复制</span></button></div></div>");
                builder.Append(preBlock);
                builder.Append("</div>");
                codeIndex++;
                cursor = close + "</pre>".Length;
            }

            return builder.ToString();
        }

        private static string ExtractLanguageLabel(string preBlock)
        {
            System.Text.RegularExpressions.Match classMatch = CodeClassRegex.Match(preBlock);
            if (!classMatch.Success) return string.Empty;
            string[] classes = classMatch.Groups[1].Value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < classes.Length; i++)
            {
                string name = classes[i];
                if (name.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
                    return name.Substring("language-".Length);
            }
            return string.Empty;
        }

        private static bool IsSqlCodeBlock(string preBlock)
        {
            System.Text.RegularExpressions.Match classMatch = CodeClassRegex.Match(preBlock);
            bool hasLanguageClass = false;
            if (classMatch.Success)
            {
                string[] classes = classMatch.Groups[1].Value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < classes.Length; i++)
                {
                    string name = classes[i];
                    if (!name.StartsWith("language-", StringComparison.OrdinalIgnoreCase)) continue;
                    hasLanguageClass = true;
                    string lang = name.Substring("language-".Length);
                    if (SqlLanguages.Contains(lang)) return true;
                }
            }

            if (hasLanguageClass) return false;
            string body = ExtractDecodedCodeBody(preBlock);
            return SqlStartRegex.IsMatch(body);
        }

        private static string ExtractDecodedCodeBody(string preBlock)
        {
            int codeOpen = preBlock.IndexOf("<code", StringComparison.OrdinalIgnoreCase);
            if (codeOpen >= 0)
            {
                int codeOpenEnd = preBlock.IndexOf('>', codeOpen);
                int codeClose = codeOpenEnd < 0 ? -1 : preBlock.LastIndexOf("</code>", StringComparison.OrdinalIgnoreCase);
                if (codeOpenEnd >= 0 && codeClose > codeOpenEnd)
                    return WebUtility.HtmlDecode(preBlock.Substring(codeOpenEnd + 1, codeClose - codeOpenEnd - 1));
            }

            int preOpenEnd = preBlock.IndexOf('>');
            int preClose = preBlock.LastIndexOf("</pre>", StringComparison.OrdinalIgnoreCase);
            if (preOpenEnd >= 0 && preClose > preOpenEnd)
                return WebUtility.HtmlDecode(preBlock.Substring(preOpenEnd + 1, preClose - preOpenEnd - 1));
            return string.Empty;
        }

        private static string LoadEmbeddedIcon(string resourceName)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null) return string.Empty;
                using (MemoryStream memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return Convert.ToBase64String(memory.ToArray());
                }
            }
        }

        private static void AppendTurn(
            StringBuilder body,
            AiChatTurn turn,
            int index,
            AiSentCall response,
            AiChatTurn pairedAssistant,
            bool allowSqlCompare,
            string imagesDirectory)
        {
            bool assistant = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase);
            bool isPending = index < 0;
            if (assistant)
                body.Append(turn.IsError ? "<div class=\"turn assistant error\">" : "<div class=\"turn assistant\">");
            else
                body.Append("<div class=\"turn user\">");
            body.Append("<div class=\"stack\"><div class=\"bubble\">");
            if (assistant)
            {
                body.Append(DecorateCode(AssistantFragment(turn.Text), index, allowSqlCompare));
            }
            else
            {
                bool hasImages = turn.Images != null && turn.Images.Count > 0;
                bool hasText = !string.IsNullOrEmpty(turn.Text);
                if (hasImages)
                {
                    string turnKey = isPending ? "pending" : index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    body.Append(hasText ? "<div class=\"turn-images\">" : "<div class=\"turn-images only\">");
                    for (int imgIndex = 0; imgIndex < turn.Images.Count; imgIndex++)
                    {
                        AiImageAttachment image = turn.Images[imgIndex];
                        if (image == null) continue;
                        string dataUri = AiImageHelper.TryLoadDataUri(image, imagesDirectory);
                        string alt = WebUtility.HtmlEncode(image.FileName ?? "图片");
                        string title = TipAttribute("点击查看大图\n" + image.SummaryText());
                        if (!string.IsNullOrEmpty(dataUri))
                        {
                            string href = "https://db2sheet.invalid/image/"
                                + turnKey + "/" + imgIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            body.Append("<a class=\"turn-image-link\" draggable=\"false\" href=\"").Append(href)
                                .Append("\" title=\"").Append(title).Append("\">")
                                .Append("<img class=\"turn-image\" src=\"").Append(dataUri).Append("\" alt=\"").Append(alt).Append("\"></a>");
                        }
                        else
                        {
                            body.Append("<span class=\"turn-image-missing\">[图片已清理：").Append(alt).Append("]</span>");
                        }
                    }
                    body.Append("</div>");
                }
                if (hasText)
                    body.Append(WebUtility.HtmlEncode(turn.Text));
            }
            body.Append("</div>");
            if (!assistant && turn.Call != null)
            {
                string info = FormatTurnMeta(turn.Call, pairedAssistant, isPending);
                if (!string.IsNullOrEmpty(info))
                {
                    body.Append("<div class=\"meta turn-info\">");
                    body.Append(WebUtility.HtmlEncode(info));
                    body.Append("</div>");
                }
            }

            if (!assistant && ((turn.Sent != null && turn.Sent.Count > 0) || turn.Call != null))
            {
                string href = isPending
                    ? "https://db2sheet.invalid/sent/pending"
                    : "https://db2sheet.invalid/sent/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                body.Append("<a class=\"meta\" href=\"").Append(href).Append("\" title=\"");
                body.Append(TipAttribute(AppPresentation.AiSentLinkTip));
                body.Append("\">").Append(WebUtility.HtmlEncode(AppPresentation.AiSentLink)).Append("</a>");
            }

            if (assistant && turn.InputTokens.HasValue && turn.OutputTokens.HasValue)
            {
                body.Append("<div class=\"meta\">");
                body.Append(WebUtility.HtmlEncode(AiTokenText.Format(turn.InputTokens.Value, turn.OutputTokens.Value)));
                body.Append("</div>");
            }

            if (assistant && HasResponse(response))
            {
                string href = "https://db2sheet.invalid/response/"
                    + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                body.Append("<a class=\"meta\" href=\"").Append(href).Append("\" title=\"");
                body.Append(TipAttribute(AppPresentation.AiResponseLinkTip));
                body.Append("\">").Append(WebUtility.HtmlEncode(AppPresentation.AiResponseLink)).Append("</a>");
            }

            body.Append("</div></div>");
        }

        /// <summary>生成用户气泡下方的精简模型、思考强度、状态与耗时摘要；旧记录缺失字段按项省略。</summary>
        private static string FormatTurnMeta(AiSentCall call, AiChatTurn pairedAssistant, bool isPending)
        {
            List<string> parts = new List<string>();
            string model = !string.IsNullOrWhiteSpace(call.ModelDisplayName) || !string.IsNullOrWhiteSpace(call.ModelId)
                ? AiModelCaption.Audit(call.ModelDisplayName, call.ModelId).Trim(' ', '/')
                : string.Empty;
            if (model.Length > 0)
                parts.Add(model);
            if (!string.IsNullOrWhiteSpace(call.ThinkingLevel))
                parts.Add("思考：" + AiThinkingLevels.DisplayName(call.ThinkingLevel));
            string status = FormatCallStatus(call, pairedAssistant, isPending);
            if (status.Length > 0)
                parts.Add(status);
            if (!isPending && call.ElapsedMs.HasValue)
                parts.Add(call.ElapsedMs.Value.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture) + " ms");
            return string.Join(" · ", parts);
        }

        private static string FormatCallStatus(AiSentCall call, AiChatTurn pairedAssistant, bool isPending)
        {
            if (isPending)
                return "请求中…";
            bool failed = (pairedAssistant != null && pairedAssistant.IsError)
                || !string.IsNullOrWhiteSpace(call.Failure);
            if (!failed && pairedAssistant == null
                && (string.Equals(call.Stage, "constructed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(call.Stage, "sent", StringComparison.OrdinalIgnoreCase)))
                return "请求中…";
            if (string.Equals(call.Stage, "http-error", StringComparison.OrdinalIgnoreCase) && call.HttpStatus.HasValue)
                return "失败（HTTP " + call.HttpStatus.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "）";
            if (string.Equals(call.Stage, "parse-failed", StringComparison.OrdinalIgnoreCase))
                return "解析失败";
            if (string.Equals(call.Stage, "network-failed", StringComparison.OrdinalIgnoreCase))
                return "网络失败";
            if (failed)
                return "失败";
            if (string.Equals(call.Stage, "completed", StringComparison.OrdinalIgnoreCase)
                || call.HttpStatus.HasValue
                || pairedAssistant != null)
                return "成功";
            return string.Empty;
        }

        private static bool HasResponse(AiSentCall call)
        {
            return call != null
                && (!string.IsNullOrEmpty(call.ResponseHeaders)
                    || !string.IsNullOrEmpty(call.ResponseBody)
                    || !string.IsNullOrEmpty(call.Failure)
                    || call.HttpStatus.HasValue);
        }

        private static string TipAttribute(string tip)
        {
            string encoded = WebUtility.HtmlEncode(tip ?? string.Empty);
            return encoded.Replace("\r\n", "&#10;").Replace("\n", "&#10;");
        }
    }
}
