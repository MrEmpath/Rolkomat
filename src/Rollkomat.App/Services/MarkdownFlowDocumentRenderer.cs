using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Rollkomat.App.Themes;

namespace Rollkomat.App.Services;

/// <summary>
/// Table-of-contents entry linked directly to its rendered heading block in a WPF <see cref="FlowDocument"/>.
/// </summary>
public sealed record UserGuideTocItem(string Title, int Level, Block TargetBlock)
{
    /// <summary>
    /// Left indentation margin scaled by heading depth for clean visual hierarchy in the sidebar.
    /// </summary>
    public Thickness Indentation => new(Math.Max(0, (Level - 1) * 14), 2, 4, 2);

    /// <summary>
    /// Bold weight for top-level headings, regular weight for sub-sections.
    /// </summary>
    public FontWeight DisplayWeight => Level <= 2 ? FontWeights.SemiBold : FontWeights.Normal;
}

/// <summary>
/// Output of rendering a Markdown document into a WPF <see cref="FlowDocument"/> with an extracted Table of Contents.
/// </summary>
public sealed record RenderedMarkdownDocument(
    FlowDocument Document,
    IReadOnlyList<UserGuideTocItem> TableOfContents);

/// <summary>
/// Lightweight, zero-dependency, 100% offline GitHub Flavored Markdown renderer targeting WPF <see cref="FlowDocument"/>.
/// Supports headings (H1-H4), paragraphs, fenced code blocks, GFM pipe tables, blockquotes,
/// ordered/unordered lists, thematic breaks, bold/italic emphasis, and inline code spans.
/// </summary>
public static class MarkdownFlowDocumentRenderer
{
    private static readonly Regex OrderedListRegex = new(@"^\s*\d+\.\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex UnorderedListRegex = new(@"^\s*[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableSeparatorCellRegex = new(@"^:?-{3,}:?$", RegexOptions.Compiled);

    private static readonly Brush FallbackHeadingBrush = FreezeBrush("#E6E8EC");
    private static readonly Brush FallbackBodyBrush = FreezeBrush("#C3C8D2");
    private static readonly Brush FallbackMutedBrush = FreezeBrush("#9AA1AE");
    private static readonly Brush FallbackDividerBrush = FreezeBrush("#2E323A");
    private static readonly Brush FallbackCodeBackgroundBrush = FreezeBrush("#17191D");
    private static readonly Brush FallbackCodeBorderBrush = FreezeBrush("#2E323A");
    private static readonly Brush FallbackInlineCodeBackgroundBrush = FreezeBrush("#24272D");
    private static readonly Brush FallbackQuoteBackgroundBrush = FreezeBrush("#1A2436");
    private static readonly Brush FallbackQuoteBorderBrush = FreezeBrush("#4C8BF5");
    private static readonly Brush FallbackTableHeaderBackgroundBrush = FreezeBrush("#24272D");
    private static readonly Brush FallbackTableStripeBackgroundBrush = FreezeBrush("#191B1F");
    private static readonly Brush FallbackLinkBrush = FreezeBrush("#4C8BF5");

    private static Brush HeadingBrush => ThemeManager.GetBrush("TextPrimaryBrush", FallbackHeadingBrush);
    private static Brush BodyBrush => ThemeManager.GetBrush("TextSecondaryBrush", FallbackBodyBrush);
    private static Brush MutedBrush => ThemeManager.GetBrush("TextMutedBrush", FallbackMutedBrush);
    private static Brush DividerBrush => ThemeManager.GetBrush("BorderBrush", FallbackDividerBrush);
    private static Brush CodeBackgroundBrush => ThemeManager.GetBrush("InputBgBrush", FallbackCodeBackgroundBrush);
    private static Brush CodeBorderBrush => ThemeManager.GetBrush("BorderBrush", FallbackCodeBorderBrush);
    private static Brush InlineCodeBackgroundBrush => ThemeManager.GetBrush("SurfaceAltBrush", FallbackInlineCodeBackgroundBrush);
    private static Brush QuoteBackgroundBrush => ThemeManager.GetBrush("AccentTintBrush", FallbackQuoteBackgroundBrush);
    private static Brush QuoteBorderBrush => ThemeManager.GetBrush("AccentBrush", FallbackQuoteBorderBrush);
    private static Brush TableHeaderBackgroundBrush => ThemeManager.GetBrush("SurfaceAltBrush", FallbackTableHeaderBackgroundBrush);
    private static Brush TableStripeBackgroundBrush => ThemeManager.GetBrush("RowAltBgBrush", FallbackTableStripeBackgroundBrush);
    private static Brush LinkBrush => ThemeManager.GetBrush("AccentBrush", FallbackLinkBrush);

    private static readonly FontFamily BodyFont = new("Segoe UI");
    private static readonly FontFamily MonoFont = new("Consolas");

    /// <summary>
    /// Converts raw Markdown text into a styled WPF <see cref="FlowDocument"/> and clickable Table of Contents.
    /// </summary>
    public static RenderedMarkdownDocument Render(string markdown)
    {
        var document = new FlowDocument
        {
            FontFamily = BodyFont,
            FontSize = 14,
            Foreground = BodyBrush,
            PagePadding = new Thickness(28, 22, 32, 36),
            TextAlignment = TextAlignment.Left
        };

        var toc = new List<UserGuideTocItem>();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return new RenderedMarkdownDocument(document, toc);
        }

        string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int index = 0;

        while (index < lines.Length)
        {
            string line = lines[index];
            string trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                index++;
                continue;
            }

            // Fenced code block (```lang ... ```)
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                string languageTag = trimmed[3..].Trim();
                index++;
                var codeLines = new List<string>();
                while (index < lines.Length && !lines[index].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    codeLines.Add(lines[index]);
                    index++;
                }

                if (index < lines.Length)
                {
                    index++; // Consume closing fence
                }

                document.Blocks.Add(BuildCodeBlock(string.Join(Environment.NewLine, codeLines), languageTag));
                continue;
            }

            // Thematic break (---, ***, ___)
            if (IsThematicBreak(trimmed))
            {
                document.Blocks.Add(BuildHorizontalRule());
                index++;
                continue;
            }

            // Heading (# .. ####)
            if (TryParseHeading(trimmed, out int level, out string headingText))
            {
                Paragraph headingBlock = BuildHeading(headingText, level);
                document.Blocks.Add(headingBlock);
                if (level <= 3)
                {
                    toc.Add(new UserGuideTocItem(StripMarkdownForToc(headingText), level, headingBlock));
                }

                index++;
                continue;
            }

            // Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (index < lines.Length && lines[index].Trim().StartsWith('>'))
                {
                    string qLine = lines[index].TrimStart();
                    qLine = qLine.Length > 1 && qLine[1] == ' ' ? qLine[2..] : qLine[1..];
                    quoteLines.Add(qLine);
                    index++;
                }

                document.Blocks.Add(BuildBlockquote(quoteLines));
                continue;
            }

            // GFM Pipe Table
            if (index + 1 < lines.Length && IsTableHeader(lines[index], lines[index + 1]))
            {
                string[] headers = SplitTableRow(lines[index]);
                index += 2; // Skip header and separator row
                var dataRows = new List<string[]>();
                while (index < lines.Length && lines[index].Contains('|') && !string.IsNullOrWhiteSpace(lines[index]))
                {
                    dataRows.Add(SplitTableRow(lines[index]));
                    index++;
                }

                document.Blocks.Add(BuildTable(headers, dataRows));
                continue;
            }

            // Unordered list (- / * / +)
            if (UnorderedListRegex.IsMatch(line))
            {
                List list = BuildList(lines, ref index, isOrdered: false);
                document.Blocks.Add(list);
                continue;
            }

            // Ordered list (1. 2. ...)
            if (OrderedListRegex.IsMatch(line))
            {
                List list = BuildList(lines, ref index, isOrdered: true);
                document.Blocks.Add(list);
                continue;
            }

            // Standard paragraph (collect contiguous non-structural lines)
            var paragraphLines = new List<string>();
            while (index < lines.Length && !IsBlockStart(lines, index))
            {
                paragraphLines.Add(lines[index].Trim());
                index++;
            }

            if (paragraphLines.Count > 0)
            {
                var paragraph = new Paragraph
                {
                    Margin = new Thickness(0, 0, 0, 10),
                    LineHeight = 22
                };
                AppendInlines(paragraph.Inlines, string.Join(" ", paragraphLines));
                document.Blocks.Add(paragraph);
            }
        }

        return new RenderedMarkdownDocument(document, toc);
    }

    private static bool IsBlockStart(string[] lines, int index)
    {
        string line = lines[index];
        string trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
            trimmed.StartsWith('>') ||
            IsThematicBreak(trimmed) ||
            TryParseHeading(trimmed, out _, out _) ||
            UnorderedListRegex.IsMatch(line) ||
            OrderedListRegex.IsMatch(line))
        {
            return true;
        }

        return index + 1 < lines.Length && IsTableHeader(line, lines[index + 1]);
    }

    private static bool IsThematicBreak(string trimmed)
    {
        if (trimmed.Length < 3)
        {
            return false;
        }

        char first = trimmed[0];
        if (first is not ('-' or '*' or '_'))
        {
            return false;
        }

        int count = 0;
        foreach (char c in trimmed)
        {
            if (c == first)
            {
                count++;
            }
            else if (c != ' ')
            {
                return false;
            }
        }

        return count >= 3;
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        int hashes = 0;
        while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#')
        {
            hashes++;
        }

        if (hashes == 0 || hashes >= trimmed.Length || trimmed[hashes] != ' ')
        {
            return false;
        }

        level = Math.Clamp(hashes, 1, 4);
        text = trimmed[(hashes + 1)..].Trim().TrimEnd('#').Trim();
        return text.Length > 0;
    }

    private static Paragraph BuildHeading(string text, int level)
    {
        double fontSize = level switch
        {
            1 => 24,
            2 => 18.5,
            3 => 15.5,
            _ => 14
        };

        Thickness margin = level switch
        {
            1 => new Thickness(0, 4, 0, 14),
            2 => new Thickness(0, 22, 0, 10),
            3 => new Thickness(0, 16, 0, 8),
            _ => new Thickness(0, 12, 0, 6)
        };

        var paragraph = new Paragraph
        {
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Foreground = HeadingBrush,
            Margin = margin,
            KeepWithNext = true
        };

        if (level <= 2)
        {
            paragraph.BorderBrush = DividerBrush;
            paragraph.BorderThickness = new Thickness(0, 0, 0, 1);
            paragraph.Padding = new Thickness(0, 0, 0, 5);
        }

        AppendInlines(paragraph.Inlines, text);
        return paragraph;
    }

    private static Block BuildHorizontalRule()
    {
        return new Paragraph
        {
            Margin = new Thickness(0, 10, 0, 14),
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            FontSize = 2
        };
    }

    private static Section BuildCodeBlock(string code, string languageTag)
    {
        var section = new Section
        {
            Background = CodeBackgroundBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 10),
            Margin = new Thickness(0, 4, 0, 14)
        };

        if (!string.IsNullOrWhiteSpace(languageTag))
        {
            section.Blocks.Add(new Paragraph(new Run(languageTag.ToUpperInvariant()))
            {
                FontFamily = MonoFont,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = MutedBrush,
                Margin = new Thickness(0, 0, 0, 4)
            });
        }

        section.Blocks.Add(new Paragraph(new Run(code))
        {
            FontFamily = MonoFont,
            FontSize = 12.5,
            Foreground = HeadingBrush,
            Margin = new Thickness(0),
            LineHeight = 18
        });

        return section;
    }

    private static Section BuildBlockquote(IReadOnlyList<string> quoteLines)
    {
        var section = new Section
        {
            Background = QuoteBackgroundBrush,
            BorderBrush = QuoteBorderBrush,
            BorderThickness = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 4, 0, 14)
        };

        var currentParagraphLines = new List<string>();
        foreach (string line in quoteLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushQuoteParagraph(section, currentParagraphLines);
            }
            else if (UnorderedListRegex.IsMatch(line))
            {
                FlushQuoteParagraph(section, currentParagraphLines);
                Match match = UnorderedListRegex.Match(line);
                var bulletParagraph = new Paragraph
                {
                    Margin = new Thickness(8, 2, 0, 2),
                    LineHeight = 20
                };
                bulletParagraph.Inlines.Add(new Run("• "));
                AppendInlines(bulletParagraph.Inlines, match.Groups[1].Value.Trim());
                section.Blocks.Add(bulletParagraph);
            }
            else
            {
                currentParagraphLines.Add(line.Trim());
            }
        }

        FlushQuoteParagraph(section, currentParagraphLines);
        return section;
    }

    private static void FlushQuoteParagraph(Section section, List<string> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 2, 0, 4),
            LineHeight = 21
        };
        AppendInlines(paragraph.Inlines, string.Join(" ", lines));
        section.Blocks.Add(paragraph);
        lines.Clear();
    }

    private static List BuildList(string[] lines, ref int index, bool isOrdered)
    {
        var list = new List
        {
            MarkerStyle = isOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 2, 0, 12),
            Padding = new Thickness(24, 0, 0, 0)
        };

        Regex regex = isOrdered ? OrderedListRegex : UnorderedListRegex;

        while (index < lines.Length)
        {
            string line = lines[index];
            Match match = regex.Match(line);
            if (!match.Success)
            {
                break;
            }

            int baseIndent = CountLeadingSpaces(line);
            var itemParagraph = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 4),
                LineHeight = 21
            };
            AppendInlines(itemParagraph.Inlines, match.Groups[1].Value.Trim());

            var listItem = new ListItem(itemParagraph);
            index++;

            // Collect indented nested sub-bullets beneath this item.
            while (index < lines.Length)
            {
                string nextLine = lines[index];
                if (string.IsNullOrWhiteSpace(nextLine))
                {
                    break;
                }

                int nextIndent = CountLeadingSpaces(nextLine);
                if (nextIndent <= baseIndent)
                {
                    break;
                }

                if (UnorderedListRegex.IsMatch(nextLine))
                {
                    listItem.Blocks.Add(BuildList(lines, ref index, isOrdered: false));
                }
                else if (OrderedListRegex.IsMatch(nextLine))
                {
                    listItem.Blocks.Add(BuildList(lines, ref index, isOrdered: true));
                }
                else
                {
                    itemParagraph.Inlines.Add(new Run(" "));
                    AppendInlines(itemParagraph.Inlines, nextLine.Trim());
                    index++;
                }
            }

            list.ListItems.Add(listItem);
        }

        return list;
    }

    private static bool IsTableHeader(string headerLine, string separatorLine)
    {
        if (!headerLine.Contains('|') || !separatorLine.Contains('|'))
        {
            return false;
        }

        string[] sepCells = SplitTableRow(separatorLine);
        if (sepCells.Length == 0)
        {
            return false;
        }

        foreach (string cell in sepCells)
        {
            if (!TableSeparatorCellRegex.IsMatch(cell.Trim()))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] SplitTableRow(string rawLine)
    {
        string trimmed = rawLine.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|'))
        {
            trimmed = trimmed[..^1];
        }

        // Handle escaped pipes inside table cells (e.g., `"static" \| "slow"`).
        var cells = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
            }
            else if (trimmed[i] == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(trimmed[i]);
            }
        }

        cells.Add(current.ToString().Trim());
        return cells.ToArray();
    }

    private static Table BuildTable(string[] headers, IReadOnlyList<string[]> dataRows)
    {
        int columnCount = headers.Length;
        var table = new Table
        {
            CellSpacing = 0,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 6, 0, 14)
        };

        for (int c = 0; c < columnCount; c++)
        {
            table.Columns.Add(new TableColumn());
        }

        var headerGroup = new TableRowGroup();
        var headerRow = new TableRow { Background = TableHeaderBackgroundBrush };
        for (int c = 0; c < columnCount; c++)
        {
            var p = new Paragraph
            {
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = HeadingBrush,
                Margin = new Thickness(0)
            };
            AppendInlines(p.Inlines, headers[c]);

            headerRow.Cells.Add(new TableCell(p)
            {
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(0, 0, c < columnCount - 1 ? 1 : 0, 1),
                Padding = new Thickness(8, 6, 8, 6)
            });
        }

        headerGroup.Rows.Add(headerRow);
        table.RowGroups.Add(headerGroup);

        var bodyGroup = new TableRowGroup();
        for (int r = 0; r < dataRows.Count; r++)
        {
            string[] rowCells = dataRows[r];
            var row = new TableRow
            {
                Background = r % 2 == 1 ? TableStripeBackgroundBrush : Brushes.White
            };

            for (int c = 0; c < columnCount; c++)
            {
                string cellText = c < rowCells.Length ? rowCells[c] : string.Empty;
                var p = new Paragraph
                {
                    FontSize = 13,
                    Margin = new Thickness(0),
                    LineHeight = 19
                };
                AppendInlines(p.Inlines, cellText);

                row.Cells.Add(new TableCell(p)
                {
                    BorderBrush = DividerBrush,
                    BorderThickness = new Thickness(0, 0, c < columnCount - 1 ? 1 : 0, r < dataRows.Count - 1 ? 1 : 0),
                    Padding = new Thickness(8, 6, 8, 6)
                });
            }

            bodyGroup.Rows.Add(row);
        }

        table.RowGroups.Add(bodyGroup);
        return table;
    }

    private static void AppendInlines(InlineCollection target, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int i = 0;
        var plainBuffer = new StringBuilder();

        void FlushPlain()
        {
            if (plainBuffer.Length > 0)
            {
                target.Add(new Run(plainBuffer.ToString()));
                plainBuffer.Clear();
            }
        }

        while (i < text.Length)
        {
            // Inline code (`...`)
            if (text[i] == '`')
            {
                int tickCount = 1;
                while (i + tickCount < text.Length && text[i + tickCount] == '`')
                {
                    tickCount++;
                }

                string delimiter = new('`', tickCount);
                int closeIndex = text.IndexOf(delimiter, i + tickCount, StringComparison.Ordinal);
                if (closeIndex > i + tickCount)
                {
                    FlushPlain();
                    string codeText = text[(i + tickCount)..closeIndex].Trim();
                    target.Add(new Run($" {codeText} ")
                    {
                        FontFamily = MonoFont,
                        FontSize = 12.5,
                        Background = InlineCodeBackgroundBrush,
                        Foreground = HeadingBrush
                    });
                    i = closeIndex + tickCount;
                    continue;
                }
            }

            // Bold (**...**)
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                int closeIndex = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (closeIndex > i + 2)
                {
                    FlushPlain();
                    var bold = new Bold();
                    AppendInlines(bold.Inlines, text[(i + 2)..closeIndex]);
                    target.Add(bold);
                    i = closeIndex + 2;
                    continue;
                }
            }

            // Italic (*...*)
            if (text[i] == '*' && (i + 1 >= text.Length || text[i + 1] != '*'))
            {
                int closeIndex = text.IndexOf('*', i + 1);
                if (closeIndex > i + 1)
                {
                    FlushPlain();
                    var italic = new Italic();
                    AppendInlines(italic.Inlines, text[(i + 1)..closeIndex]);
                    target.Add(italic);
                    i = closeIndex + 1;
                    continue;
                }
            }

            // Markdown link ([label](target)) — rendered safely as highlighted text without shell execution.
            if (text[i] == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        FlushPlain();
                        string label = text[(i + 1)..closeBracket];
                        target.Add(new Run(label)
                        {
                            Foreground = LinkBrush,
                            FontWeight = FontWeights.Medium
                        });
                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            plainBuffer.Append(text[i]);
            i++;
        }

        FlushPlain();
    }

    private static string StripMarkdownForToc(string headingText)
    {
        return headingText
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("*", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static int CountLeadingSpaces(string line)
    {
        int spaces = 0;
        foreach (char c in line)
        {
            if (c == ' ')
            {
                spaces++;
            }
            else if (c == '\t')
            {
                spaces += 4;
            }
            else
            {
                break;
            }
        }

        return spaces;
    }

    private static SolidColorBrush FreezeBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
