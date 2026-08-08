using HtmlAgilityPack;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StructSpecAssistant.Core;

public sealed record ReaderCompileProgress(int Current, int Total, string StandardName);

public sealed class ContinuousReaderCompiler
{
    public static string GetFileName(string standardKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"reader-v3|{standardKey}"));
        return $"{Convert.ToHexString(hash)[..20].ToLowerInvariant()}.html";
    }

    public async Task<CompiledReaderDocument> CompileAsync(
        string libraryRoot,
        string outputRoot,
        StandardDocument standard,
        IReadOnlyList<ReadingPage> pages,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        libraryRoot = Path.GetFullPath(libraryRoot);
        outputRoot = Path.GetFullPath(outputRoot);
        Directory.CreateDirectory(outputRoot);
        var fileName = GetFileName(standard.Key);
        var outputPath = Path.Combine(outputRoot, fileName);
        if (!force && File.Exists(outputPath))
        {
            var existing = new FileInfo(outputPath);
            return new(standard.Key, standard.Name, fileName, pages.Count, existing.Length);
        }

        var pageMap = pages.ToDictionary(
            page => NormalizePath(page.SourcePath),
            page => page,
            StringComparer.OrdinalIgnoreCase);
        var targetMap = pages.ToDictionary(
            page => NormalizePath(page.SourcePath),
            page => new ReaderTarget($"reader-page-{page.Position}", $"r{page.Position}-"),
            StringComparer.OrdinalIgnoreCase);

        var builder = new StringBuilder(Math.Max(32_768, pages.Count * 12_000));
        builder.Append(BuildHead(standard.Name));
        foreach (var page in pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedPath = NormalizePath(page.SourcePath);
            var localPath = ResolveWithinRoot(libraryRoot, normalizedPath);
            var target = targetMap[normalizedPath];
            var content = File.Exists(localPath)
                ? await File.ReadAllTextAsync(localPath, Encoding.UTF8, cancellationToken)
                : $"<p class=\"reader-error\">源页面缺失：{HtmlEntity.Entitize(normalizedPath)}</p>";
            var body = PreparePageBody(content, normalizedPath, libraryRoot, pageMap, targetMap, target.Prefix);
            var originalUrl = $"https://spec.local/{EscapePath(normalizedPath)}";
            builder.Append("<section class=\"source-page\" id=\"")
                .Append(target.PageId)
                .Append("\" data-source=\"")
                .Append(HtmlEntity.Entitize(normalizedPath))
                .Append("\" data-position=\"")
                .Append(page.Position)
                .Append("\" data-total=\"")
                .Append(page.Total)
                .Append("\"><div class=\"source-label\">")
                .Append(HtmlEntity.Entitize(standard.Name))
                .Append(" · 原第 ")
                .Append(page.Position)
                .Append('/')
                .Append(page.Total)
                .Append(" 页</div><article>")
                .Append("<div class=\"organized-view\">")
                .Append(body)
                .Append("</div><iframe class=\"original-view\" title=\"原版页面\" loading=\"lazy\" data-src=\"")
                .Append(HtmlEntity.Entitize(originalUrl))
                .Append("\"></iframe></article></section>");
        }
        builder.Append(BuildScript(targetMap));
        builder.Append("</main></body></html>");

        var tempPath = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, builder.ToString(), new UTF8Encoding(false), cancellationToken);
        File.Move(tempPath, outputPath, true);
        var info = new FileInfo(outputPath);
        return new(standard.Key, standard.Name, fileName, pages.Count, info.Length);
    }

    private static string PreparePageBody(
        string html,
        string sourcePath,
        string libraryRoot,
        IReadOnlyDictionary<string, ReadingPage> pageMap,
        IReadOnlyDictionary<string, ReaderTarget> targetMap,
        string prefix)
    {
        var document = new HtmlDocument();
        document.LoadHtml(PromotionalContentCleaner.Clean(html, out _));
        foreach (var node in document.DocumentNode
                     .SelectNodes("//script|//iframe|//object|//embed|//form|//base|//meta|//link|//style")
                     ?.ToList() ?? [])
            node.Remove();

        var root = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
        foreach (var node in root.DescendantsAndSelf())
        {
            var id = node.GetAttributeValue("id", string.Empty);
            if (!string.IsNullOrWhiteSpace(id)) node.SetAttributeValue("id", prefix + id);
            var name = node.GetAttributeValue("name", string.Empty);
            if (!string.IsNullOrWhiteSpace(name)) node.SetAttributeValue("name", prefix + name);
            foreach (var attributeName in new[] { "onclick", "onload", "onerror", "onmouseover" })
                node.Attributes.Remove(attributeName);

            if (node.Name.Equals("img", StringComparison.OrdinalIgnoreCase))
            {
                node.SetAttributeValue("loading", "lazy");
                node.Attributes.Remove("srcset");
                RewriteResource(node, "src", sourcePath, libraryRoot);
            }
            else if (node.Name.Equals("a", StringComparison.OrdinalIgnoreCase))
            {
                RewriteLink(node, sourcePath, libraryRoot, pageMap, targetMap, prefix);
            }
        }
        return root.InnerHtml;
    }

    private static void RewriteResource(HtmlNode node, string attributeName, string sourcePath, string libraryRoot)
    {
        var value = node.GetAttributeValue(attributeName, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value) ||
            value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        var resolved = ResolveRelativeSource(sourcePath, value, libraryRoot);
        node.SetAttributeValue(attributeName, resolved is null
            ? string.Empty
            : $"https://spec.local/{EscapePath(resolved)}");
    }

    private static void RewriteLink(
        HtmlNode node,
        string sourcePath,
        string libraryRoot,
        IReadOnlyDictionary<string, ReadingPage> pageMap,
        IReadOnlyDictionary<string, ReaderTarget> targetMap,
        string prefix)
    {
        var value = node.GetAttributeValue("href", string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value)) return;
        if (value.StartsWith('#'))
        {
            node.SetAttributeValue("href", $"#{prefix}{value[1..]}");
            return;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            node.SetAttributeValue("href", "#");
            return;
        }

        var parts = value.Split('#', 2);
        var resolved = ResolveRelativeSource(sourcePath, parts[0], libraryRoot);
        if (resolved is not null && pageMap.ContainsKey(resolved) && targetMap.TryGetValue(resolved, out var target))
        {
            var fragment = parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1])
                ? $"{target.Prefix}{Uri.UnescapeDataString(parts[1])}"
                : target.PageId;
            node.SetAttributeValue("href", $"#{fragment}");
            return;
        }
        node.SetAttributeValue("href", "#");
    }

    private static string? ResolveRelativeSource(string sourcePath, string value, string libraryRoot)
    {
        var clean = Uri.UnescapeDataString(value.Split('?', '#')[0]).Replace('/', Path.DirectorySeparatorChar);
        var pagePath = ResolveWithinRoot(libraryRoot, sourcePath);
        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(pagePath)!, clean));
        var root = Path.EndsInDirectorySeparator(libraryRoot)
            ? libraryRoot
            : libraryRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? NormalizePath(Path.GetRelativePath(libraryRoot, candidate))
            : null;
    }

    private static string ResolveWithinRoot(string root, string relative)
    {
        var candidate = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var safeRoot = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"阅读源路径越界：{relative}");
        return candidate;
    }

    private static string BuildHead(string standardName) => $$$"""
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{{HtmlEntity.Entitize(standardName)}}}</title>
        <style>
        :root{color-scheme:light}*{box-sizing:border-box}html{scroll-behavior:smooth}
        body{margin:0;background:#eef2f6;color:#162534;font-family:"Microsoft YaHei UI","Segoe UI",sans-serif;line-height:1.72}
        main{max-width:1120px;margin:0 auto;padding:18px 20px 80px}
        .book-title{position:sticky;top:0;z-index:5;margin:0 -20px 18px;padding:13px 22px;background:rgba(247,250,252,.96);border-bottom:1px solid #d8e0e8;color:#174f78;font-size:18px;backdrop-filter:blur(8px)}
        .source-page{background:#fff;margin:0 0 16px;padding:18px 30px 26px;border:1px solid #dce3ea;border-radius:7px;box-shadow:0 2px 10px rgba(31,54,76,.06);overflow-wrap:anywhere}
        .source-label{margin:-18px -30px 18px;padding:7px 12px;background:#f7f9fb;border-bottom:1px solid #e4e9ee;color:#71808e;font-size:11px}
        article{font-size:15px}article p{margin:.52em 0}article img{max-width:100%;height:auto;display:block;margin:12px auto}
        article table{border-collapse:collapse;width:100%;margin:14px 0;font-size:13px}article th,article td{border:1px solid #aebbc7;padding:6px 8px;vertical-align:top}
        article th{background:#f1f5f8}article a{color:#1769aa;text-decoration:none}article a:hover{text-decoration:underline}
        .original-view{display:none;width:100%;min-height:720px;border:0;background:#fff}
        body.original-mode .organized-view{display:none}body.original-mode .original-view{display:block}
        .reader-target{outline:3px solid rgba(255,178,45,.72);background:#fff6d9!important;border-radius:3px;transition:background .35s}
        .reader-error{padding:12px;background:#fff0f0;color:#a23d3d}
        @media(max-width:760px){main{padding:8px}.book-title{margin:0 -8px 10px}.source-page{padding:13px 16px}.source-label{margin:-13px -16px 13px}}
        </style></head><body><main><h1 class="book-title">{{{HtmlEntity.Entitize(standardName)}}} · 连续原文</h1>
        """;

    private static string BuildScript(IReadOnlyDictionary<string, ReaderTarget> targetMap)
    {
        var serialized = JsonSerializer.Serialize(targetMap);
        return $$$"""
            <script>
            const readerTargets={{{serialized}}};
            const readerPositionProtocol='reader-position-v1';
            let activeTarget=null;
            let scrollSettleToken=0;
            for(const eventName of ['wheel','touchstart','pointerdown'])
              addEventListener(eventName,()=>{
                scrollSettleToken++;
                if(activeTarget)activeTarget.classList.remove('reader-target');
                activeTarget=null;
              },{passive:true});
            addEventListener('keydown',event=>{
              if(!['PageDown','PageUp','ArrowDown','ArrowUp','Home','End',' '].includes(event.key))return;
              scrollSettleToken++;
              if(activeTarget)activeTarget.classList.remove('reader-target');
              activeTarget=null;
            });
            function settleScroll(target,block){
              const token=++scrollSettleToken;
              const scroll=()=>target?.scrollIntoView({behavior:'instant',block:block||'center'});
              scroll();
              const timer=setInterval(()=>{
                if(token!==scrollSettleToken){clearInterval(timer);return;}
                scroll();
              },300);
              setTimeout(()=>clearInterval(timer),12000);
            }
            const originalObserver=new IntersectionObserver(entries=>{
              if(!document.body.classList.contains('original-mode'))return;
              for(const entry of entries){
                if(entry.isIntersecting&&!entry.target.src)entry.target.src=entry.target.dataset.src;
              }
            },{rootMargin:'900px 0px'});
            window.setOriginalMode=function(show){
              document.body.classList.toggle('original-mode',!!show);
              for(const frame of document.querySelectorAll('.original-view')){
                originalObserver.observe(frame);
                if(show){
                  const rect=frame.getBoundingClientRect();
                  if(rect.bottom>=-900&&rect.top<=innerHeight+900&&!frame.src)frame.src=frame.dataset.src;
                }
              }
              return document.body.classList.contains('original-mode');
            };
            window.gotoSource=function(source,anchor){
              const info=readerTargets[source];
              if(!info)return false;
              const id=anchor?info.Prefix+anchor:info.PageId;
              const target=document.getElementById(id)||document.getElementById(info.PageId);
              if(!target)return false;
              if(document.body.classList.contains('original-mode')){
                const page=document.getElementById(info.PageId);
                const frame=page?.querySelector('.original-view');
                if(frame&&!frame.src)frame.src=frame.dataset.src;
                settleScroll(page,'start');
                setTimeout(reportReaderPosition,80);
                return true;
              }
              if(activeTarget)activeTarget.classList.remove('reader-target');
              activeTarget=target;
              target.classList.add('reader-target');
              settleScroll(target,'center');
              setTimeout(reportReaderPosition,80);
              return true;
            };
            const visibleReaderPages=new Set();
            const positionObserver=new IntersectionObserver(entries=>{
              for(const entry of entries)
                entry.isIntersecting?visibleReaderPages.add(entry.target):visibleReaderPages.delete(entry.target);
              scheduleReaderPosition();
            },{rootMargin:'-70px 0px -55% 0px',threshold:[0,.01,.25]});
            for(const page of document.querySelectorAll('.source-page'))positionObserver.observe(page);
            let positionReportTimer=0;
            function scheduleReaderPosition(){
              if(positionReportTimer)return;
              positionReportTimer=setTimeout(()=>{positionReportTimer=0;reportReaderPosition();},140);
            }
            function reportReaderPosition(){
              const candidates=[...visibleReaderPages];
              if(!candidates.length)return;
              candidates.sort((a,b)=>Math.abs(a.getBoundingClientRect().top-90)-Math.abs(b.getBoundingClientRect().top-90));
              const page=candidates[0];
              const position=Number(page.dataset.position||0);
              const prefix=`r${position}-`;
              let currentAnchor='';
              if(!document.body.classList.contains('original-mode')){
                const anchors=[...page.querySelectorAll('.organized-view [id*="clause-"]')];
                const above=anchors.filter(node=>node.getBoundingClientRect().top<=Math.min(innerHeight*.42,300));
                const current=activeTarget&&page.contains(activeTarget)&&activeTarget.id.includes('clause-')
                  ? activeTarget
                  : above.at(-1)||anchors.find(node=>node.getBoundingClientRect().bottom>90);
                if(current?.id)currentAnchor=current.id.startsWith(prefix)?current.id.slice(prefix.length):current.id;
              }
              if(globalThis.chrome?.webview)
                chrome.webview.postMessage(JSON.stringify({
                  type:readerPositionProtocol,
                  source:page.dataset.source||'',
                  position,
                  total:Number(page.dataset.total||0),
                  anchor:currentAnchor
                }));
            }
            addEventListener('scroll',scheduleReaderPosition,{passive:true});
            window.addEventListener('DOMContentLoaded',()=>{
              const p=new URLSearchParams(location.search);
              const source=p.get('source')||'';
              const anchor=p.get('anchor')||'';
              if(source)setTimeout(()=>window.gotoSource(source,anchor),40);
              setTimeout(reportReaderPosition,120);
            });
            </script>
            """;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string EscapePath(string path) =>
        string.Join("/", NormalizePath(path).Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));

    private sealed record ReaderTarget(string PageId, string Prefix);
}
