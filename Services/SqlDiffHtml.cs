using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>将 <see cref="SqlDiffResult"/> 渲染为带右侧差异概览标尺（Overview Ruler）的双栏 HTML 或纯文本 Unified Diff。</summary>
    /// <remarks>
    /// 所有 SQL 正文均经过 HTML 编码并启用受限 CSP（仅允许内联样式与本地概览标尺交互脚本，禁止外部资源与网络访问）。
    /// 纯文本输出供 WebView2 不可用时降级显示。
    /// </remarks>
    public static class SqlDiffHtml
    {
        /// <summary>生成左右 50%/50% 对齐的双栏差异 HTML 文档，右侧集成可点击跳转与拖动的差异概览标尺。</summary>
        /// <param name="result">差异计算结果。</param>
        /// <param name="leftHeader">左侧栏标题。</param>
        /// <param name="rightHeader">右侧栏标题。</param>
        /// <param name="noticeText">可选的顶部状态提示文案；为空时不渲染提示条。</param>
        /// <returns>完整 HTML 文档。</returns>
        public static string Document(
            SqlDiffResult result,
            string leftHeader,
            string rightHeader,
            string noticeText)
        {
            StringBuilder html = new StringBuilder();
            html.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
            html.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'\">");
            html.Append("<style>");
            html.Append("*{box-sizing:border-box;}");
            html.Append("html,body{height:100%;margin:0;padding:0;overflow:hidden;display:flex;flex-direction:column;background:#fff;color:#24292f;font-family:\"");
            html.Append(WebUtility.HtmlEncode(AppPresentation.DefaultFontName));
            html.Append("\",sans-serif;font-size:12px;}");
            html.Append(".notice{flex-shrink:0;padding:8px 12px;background:#f6f8fa;border-bottom:1px solid #d0d7de;color:#57606a;font-size:12px;line-height:1.4;}");
            html.Append(".diff-body{flex:1;min-height:0;display:flex;position:relative;overflow:hidden;}");
            html.Append(".diff-scroll{flex:1;min-width:0;height:100%;overflow-y:auto;overflow-x:auto;scrollbar-width:none;}");
            html.Append(".diff-scroll::-webkit-scrollbar{width:0;height:8px;}");
            html.Append(".diff-scroll::-webkit-scrollbar-thumb{background:#c5cbd3;border-radius:4px;}");
            html.Append(".diff-scroll::-webkit-scrollbar-track{background:transparent;}");
            html.Append("table.diff{width:100%;border-collapse:collapse;table-layout:fixed;font-family:\"");
            html.Append(WebUtility.HtmlEncode(AppPresentation.SqlSheetFontName));
            html.Append("\",Consolas,monospace;font-size:11px;line-height:1.45;}");
            html.Append("table.diff thead th{position:sticky;top:0;z-index:2;background:#f3f4f6;color:#24292f;font-family:\"");
            html.Append(WebUtility.HtmlEncode(AppPresentation.DefaultFontName));
            html.Append("\",sans-serif;font-size:12px;font-weight:600;text-align:left;padding:6px 10px;border-bottom:1px solid #d0d7de;}");
            html.Append("table.diff thead th.split{border-left:1px solid #d0d7de;}");
            html.Append("col.ln{width:46px;}col.code{width:calc(50% - 46px);}");
            html.Append("td{vertical-align:top;padding:1px 6px;border-bottom:1px solid #f0f2f4;}");
            html.Append("td.ln{text-align:right;color:#8c959f;background:#fafbfc;user-select:none;padding-right:8px;border-right:1px solid #e6e9ec;white-space:nowrap;}");
            html.Append("td.code{white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;padding-left:8px;}");
            html.Append("td.split{border-left:1px solid #d0d7de;}");
            html.Append("td.del{background:#ffebe9;}");
            html.Append("td.ln.del{background:#ffd7d5;color:#82071e;}");
            html.Append("td.add{background:#e6ffec;}");
            html.Append("td.ln.add{background:#ccffd8;color:#116329;}");
            html.Append("td.empty{background:#f6f8fa;}");
            html.Append("td.ln.empty{background:#f0f2f4;}");
            html.Append("td.noise{color:#57606a;}");
            html.Append("span.hl-del{background:#ffc0c0;border-radius:2px;}");
            html.Append("span.hl-add{background:#abf2bc;border-radius:2px;}");
            html.Append(".overview-ruler{width:16px;flex-shrink:0;position:relative;background:#f6f8fa;border-left:1px solid #d0d7de;cursor:pointer;user-select:none;-webkit-user-select:none;touch-action:none;}");
            html.Append(".ruler-marks{position:absolute;top:0;right:0;bottom:0;left:0;pointer-events:none;overflow:hidden;}");
            html.Append(".ruler-mark{position:absolute;border-radius:1px;}");
            html.Append(".ruler-mark.del{left:1px;width:6px;background:#d9534f;}");
            html.Append(".ruler-mark.add{right:1px;width:6px;background:#2da44e;}");
            html.Append(".ruler-thumb{position:absolute;left:0;right:0;top:0;min-height:24px;background:rgba(110,119,129,0.28);border-top:1px solid rgba(87,96,106,0.35);border-bottom:1px solid rgba(87,96,106,0.35);box-sizing:border-box;pointer-events:none;transition:background-color .1s ease;}");
            html.Append(".overview-ruler:hover .ruler-thumb{background:rgba(110,119,129,0.42);}");
            html.Append(".overview-ruler.dragging .ruler-thumb{background:rgba(110,119,129,0.55);}");
            html.Append("</style></head><body>");

            if (!string.IsNullOrWhiteSpace(noticeText))
            {
                html.Append("<div class=\"notice\">")
                    .Append(WebUtility.HtmlEncode(noticeText))
                    .Append("</div>");
            }

            html.Append("<div class=\"diff-body\">");
            html.Append("<div class=\"diff-scroll\" id=\"diffScroll\"><table class=\"diff\">");
            html.Append("<colgroup><col class=\"ln\"><col class=\"code\"><col class=\"ln\"><col class=\"code\"></colgroup>");
            html.Append("<thead><tr><th colspan=\"2\">")
                .Append(WebUtility.HtmlEncode(leftHeader ?? string.Empty))
                .Append("</th><th colspan=\"2\" class=\"split\">")
                .Append(WebUtility.HtmlEncode(rightHeader ?? string.Empty))
                .Append("</th></tr></thead><tbody>");

            if (result != null && result.Rows != null)
            {
                for (int i = 0; i < result.Rows.Count; i++)
                {
                    SqlDiffRow row = result.Rows[i];
                    string diffAttr = RowDiffAttribute(row.Kind);
                    AppendSide(html, row.LeftLineNumber, row.LeftText, row.LeftSpans, LeftKindClass(row), false, row.IgnoredNoise, diffAttr);
                    AppendSide(html, row.RightLineNumber, row.RightText, row.RightSpans, RightKindClass(row), true, row.IgnoredNoise, null);
                }
            }

            html.Append("</tbody></table></div>");
            html.Append("<div class=\"overview-ruler\" id=\"overviewRuler\" aria-hidden=\"true\">");
            html.Append("<div class=\"ruler-marks\" id=\"rulerMarks\"></div>");
            html.Append("<div class=\"ruler-thumb\" id=\"rulerThumb\"></div>");
            html.Append("</div></div>");
            html.Append(OverviewRulerScript());
            html.Append("</body></html>");
            return html.ToString();
        }

        /// <summary>生成纯文本 Unified Diff，供 WebView2 不可用时降级展示。</summary>
        /// <param name="result">差异计算结果。</param>
        /// <param name="leftHeader">左侧栏标题。</param>
        /// <param name="rightHeader">右侧栏标题。</param>
        /// <param name="noticeText">可选的状态提示文案。</param>
        /// <returns>可直接在只读等宽文本框中显示的纯文本。</returns>
        public static string Plain(
            SqlDiffResult result,
            string leftHeader,
            string rightHeader,
            string noticeText)
        {
            StringBuilder text = new StringBuilder();
            text.Append("--- ").AppendLine(leftHeader ?? string.Empty);
            text.Append("+++ ").AppendLine(rightHeader ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(noticeText))
                text.AppendLine(noticeText);
            text.AppendLine();

            if (result == null || result.Rows == null)
                return text.ToString();

            for (int i = 0; i < result.Rows.Count; i++)
            {
                SqlDiffRow row = result.Rows[i];
                switch (row.Kind)
                {
                    case SqlDiffRowKind.Unchanged:
                        if (row.LeftLineNumber.HasValue)
                            text.Append("  ").Append(FormatLineNo(row.LeftLineNumber)).Append(" | ").AppendLine(row.LeftText ?? string.Empty);
                        else if (row.RightLineNumber.HasValue)
                            text.Append("  ").Append(FormatLineNo(row.RightLineNumber)).Append(" | ").AppendLine(row.RightText ?? string.Empty);
                        break;
                    case SqlDiffRowKind.Removed:
                        text.Append("- ").Append(FormatLineNo(row.LeftLineNumber)).Append(" | ").AppendLine(row.LeftText ?? string.Empty);
                        break;
                    case SqlDiffRowKind.Added:
                        text.Append("+ ").Append(FormatLineNo(row.RightLineNumber)).Append(" | ").AppendLine(row.RightText ?? string.Empty);
                        break;
                    case SqlDiffRowKind.Modified:
                        text.Append("- ").Append(FormatLineNo(row.LeftLineNumber)).Append(" | ").AppendLine(row.LeftText ?? string.Empty);
                        text.Append("+ ").Append(FormatLineNo(row.RightLineNumber)).Append(" | ").AppendLine(row.RightText ?? string.Empty);
                        break;
                }
            }

            return text.ToString();
        }

        private static string OverviewRulerScript()
        {
            return "<script>(function(){"
                + "var scroller=document.getElementById('diffScroll');"
                + "var ruler=document.getElementById('overviewRuler');"
                + "var marksHost=document.getElementById('rulerMarks');"
                + "var thumb=document.getElementById('rulerThumb');"
                + "if(!scroller||!ruler||!marksHost||!thumb)return;"
                + "function mergeRanges(list){"
                + "if(!list.length)return list;"
                + "var out=[list[0]];"
                + "for(var i=1;i<list.length;i++){"
                + "var prev=out[out.length-1],cur=list[i];"
                + "if(cur.top<=prev.bottom+1){if(cur.bottom>prev.bottom)prev.bottom=cur.bottom;}"
                + "else{out.push(cur);}"
                + "}return out;}"
                + "function appendMarks(ranges,cls,frag){"
                + "var merged=mergeRanges(ranges);"
                + "for(var i=0;i<merged.length;i++){"
                + "var r=merged[i],el=document.createElement('div');"
                + "el.className='ruler-mark '+cls;"
                + "el.style.top=r.top+'px';"
                + "el.style.height=Math.max(3,r.bottom-r.top)+'px';"
                + "frag.appendChild(el);}}"
                + "function renderMarks(){"
                + "var trackH=ruler.clientHeight;"
                + "var scrollH=scroller.scrollHeight;"
                + "marksHost.innerHTML='';"
                + "if(trackH<=0||scrollH<=0)return;"
                + "var scrollerRect=scroller.getBoundingClientRect();"
                + "var baseTop=scroller.scrollTop-scrollerRect.top;"
                + "var rows=scroller.querySelectorAll('tbody tr[data-diff]');"
                + "var delRanges=[],addRanges=[];"
                + "for(var i=0;i<rows.length;i++){"
                + "var tr=rows[i],kind=tr.getAttribute('data-diff');"
                + "var rect=tr.getBoundingClientRect();"
                + "var top=(rect.top+baseTop)/scrollH*trackH;"
                + "var bottom=Math.max(top+3,(rect.bottom+baseTop)/scrollH*trackH);"
                + "if(bottom>trackH)bottom=trackH;"
                + "if(kind==='del'||kind==='mod')delRanges.push({top:top,bottom:bottom});"
                + "if(kind==='add'||kind==='mod')addRanges.push({top:top,bottom:bottom});"
                + "}"
                + "var frag=document.createDocumentFragment();"
                + "appendMarks(delRanges,'del',frag);"
                + "appendMarks(addRanges,'add',frag);"
                + "marksHost.appendChild(frag);}"
                + "function getThumbMetrics(){"
                + "var trackH=ruler.clientHeight,scrollH=scroller.scrollHeight,viewH=scroller.clientHeight;"
                + "var maxScroll=scrollH-viewH;"
                + "if(trackH<=0||maxScroll<=1)return {visible:false,top:0,height:0,maxScroll:0};"
                + "var thumbH=Math.min(trackH,Math.max(24,viewH/scrollH*trackH));"
                + "var maxTop=Math.max(1,trackH-thumbH);"
                + "var top=scroller.scrollTop/maxScroll*maxTop;"
                + "return {visible:true,top:top,height:thumbH,maxTop:maxTop,maxScroll:maxScroll};}"
                + "function updateThumb(){"
                + "var m=getThumbMetrics();"
                + "if(!m.visible){thumb.style.display='none';return;}"
                + "thumb.style.display='block';"
                + "thumb.style.top=m.top+'px';"
                + "thumb.style.height=m.height+'px';}"
                + "var dragging=false,dragOffset=0;"
                + "function scrollToClientY(clientY){"
                + "var m=getThumbMetrics();if(!m.visible)return;"
                + "var rect=ruler.getBoundingClientRect();"
                + "var top=clientY-rect.top-dragOffset;"
                + "if(top<0)top=0;if(top>m.maxTop)top=m.maxTop;"
                + "scroller.scrollTop=top/m.maxTop*m.maxScroll;}"
                + "ruler.addEventListener('pointerdown',function(e){"
                + "if(e.button!==0)return;"
                + "var m=getThumbMetrics();if(!m.visible)return;"
                + "var rect=ruler.getBoundingClientRect();"
                + "var y=e.clientY-rect.top;"
                + "if(y>=m.top&&y<=m.top+m.height){dragOffset=y-m.top;}"
                + "else{dragOffset=m.height/2;scrollToClientY(e.clientY);}"
                + "dragging=true;ruler.classList.add('dragging');"
                + "if(ruler.setPointerCapture)ruler.setPointerCapture(e.pointerId);"
                + "e.preventDefault();});"
                + "ruler.addEventListener('pointermove',function(e){"
                + "if(!dragging)return;scrollToClientY(e.clientY);});"
                + "function endDrag(e){"
                + "if(!dragging)return;dragging=false;ruler.classList.remove('dragging');"
                + "if(e&&ruler.releasePointerCapture){try{ruler.releasePointerCapture(e.pointerId);}catch(err){}}}"
                + "ruler.addEventListener('pointerup',endDrag);"
                + "ruler.addEventListener('pointercancel',endDrag);"
                + "var scheduled=false;"
                + "function sync(){if(scheduled)return;scheduled=true;requestAnimationFrame(function(){scheduled=false;renderMarks();updateThumb();});}"
                + "scroller.addEventListener('scroll',updateThumb,{passive:true});"
                + "window.addEventListener('resize',sync);"
                + "if(document.fonts&&document.fonts.ready)document.fonts.ready.then(sync);"
                + "renderMarks();updateThumb();"
                + "})();</script>";
        }

        private static string RowDiffAttribute(SqlDiffRowKind kind)
        {
            if (kind == SqlDiffRowKind.Removed) return " data-diff=\"del\"";
            if (kind == SqlDiffRowKind.Added) return " data-diff=\"add\"";
            if (kind == SqlDiffRowKind.Modified) return " data-diff=\"mod\"";
            return string.Empty;
        }

        private static void AppendSide(
            StringBuilder html,
            int? lineNumber,
            string text,
            IReadOnlyList<SqlDiffSpan> spans,
            string sideClass,
            bool isRightSide,
            bool noise,
            string rowDiffAttr)
        {
            if (!isRightSide)
                html.Append("<tr").Append(rowDiffAttr ?? string.Empty).Append('>');

            string splitClass = isRightSide ? " split" : string.Empty;
            string noiseClass = noise ? " noise" : string.Empty;

            html.Append("<td class=\"ln ").Append(sideClass).Append(splitClass).Append("\">");
            if (lineNumber.HasValue)
                html.Append(lineNumber.Value.ToString(CultureInfo.InvariantCulture));
            html.Append("</td>");

            html.Append("<td class=\"code ").Append(sideClass).Append(noiseClass).Append("\">");
            if (!lineNumber.HasValue)
            {
                html.Append("&nbsp;");
            }
            else if (spans != null && spans.Count > 0)
            {
                bool hasVisible = false;
                string highlightClass = isRightSide ? "hl-add" : "hl-del";
                for (int s = 0; s < spans.Count; s++)
                {
                    SqlDiffSpan span = spans[s];
                    if (string.IsNullOrEmpty(span.Text)) continue;
                    hasVisible = true;
                    if (span.Highlighted)
                    {
                        html.Append("<span class=\"").Append(highlightClass).Append("\">")
                            .Append(WebUtility.HtmlEncode(span.Text))
                            .Append("</span>");
                    }
                    else
                    {
                        html.Append(WebUtility.HtmlEncode(span.Text));
                    }
                }
                if (!hasVisible) html.Append("&nbsp;");
            }
            else if (!string.IsNullOrEmpty(text))
            {
                html.Append(WebUtility.HtmlEncode(text));
            }
            else
            {
                html.Append("&nbsp;");
            }
            html.Append("</td>");

            if (isRightSide) html.Append("</tr>");
        }

        private static string LeftKindClass(SqlDiffRow row)
        {
            if (!row.LeftLineNumber.HasValue) return "empty";
            if (row.Kind == SqlDiffRowKind.Removed || row.Kind == SqlDiffRowKind.Modified) return "del";
            return string.Empty;
        }

        private static string RightKindClass(SqlDiffRow row)
        {
            if (!row.RightLineNumber.HasValue) return "empty";
            if (row.Kind == SqlDiffRowKind.Added || row.Kind == SqlDiffRowKind.Modified) return "add";
            return string.Empty;
        }

        private static string FormatLineNo(int? lineNumber)
        {
            return lineNumber.HasValue
                ? lineNumber.Value.ToString(CultureInfo.InvariantCulture).PadLeft(4)
                : "    ";
        }
    }
}
