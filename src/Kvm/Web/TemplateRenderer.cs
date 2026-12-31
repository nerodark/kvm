using System.Text;
using System.Text.RegularExpressions;

namespace Kvm.Web;

/// <summary>
/// Renders the few ECR constructs used by the shared templates (originally rendered by Crystal's ECR):
/// the CH9329 "KVM Input" block, i.e. <c>if ch9329_input_count &gt; 0</c> wrapping a
/// <c>(1..ch9329_input_count).each do |slot|</c> loop that emits <c>&lt;%= slot %&gt;</c>.
/// </summary>
public static partial class TemplateRenderer
{
    [GeneratedRegex(@"^[ \t]*<% \(1\.\.GlobalKVM\.manager\.ch9329_input_count\)\.each do \|slot\| %>\r?\n(?<body>.*?)^[ \t]*<% end %>\r?\n", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex SlotLoop();

    [GeneratedRegex(@"^[ \t]*<% if GlobalKVM\.manager\.ch9329_input_count > 0 %>\r?\n(?<body>.*?)^[ \t]*<% end %>\r?\n", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex InputCountIf();

    public static string Render(string template, int ch9329InputCount)
    {
        // Expand the inner loop first so the remaining <% end %> belongs to the enclosing if.
        var html = SlotLoop().Replace(template, match =>
        {
            var body = match.Groups["body"].Value;
            var output = new StringBuilder();
            for (var slot = 1; slot <= ch9329InputCount; slot++)
            {
                output.Append(body.Replace("<%= slot %>", slot.ToString(), StringComparison.Ordinal));
            }

            return output.ToString();
        });
        html = InputCountIf().Replace(html, match => ch9329InputCount > 0 ? match.Groups["body"].Value : string.Empty);

        var leftover = html.IndexOf("<%", StringComparison.Ordinal);
        if (leftover >= 0)
        {
            throw new InvalidOperationException($"Unsupported ECR construct in template near: {html.Substring(leftover, Math.Min(80, html.Length - leftover))}");
        }

        return html;
    }

    public static byte[] Render(byte[] template, int ch9329InputCount) =>
        Encoding.UTF8.GetBytes(Render(Encoding.UTF8.GetString(template), ch9329InputCount));
}
