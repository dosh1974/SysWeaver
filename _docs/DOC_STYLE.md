# Documentation style guide

How every document of the SysWeaver repositories looks, reads and behaves. Follow it for markdown pages, generated html pages, READMEs and result pages.

The same file is in the `_docs` folder of every repository. The original is in the repository SysWeaver: change it there, then run `HomeBuilder -PushStyle` in SysWeaver.Home to copy it to the others. How the pages of a repository are built is in its own README.

## The short version

1. A page has **one title**, then **one lead sentence**, then its content. Always in that order.
2. A page describes **what is there now**. No history, no dates, no comparisons with older versions.
3. **Show first, explain after**: a short example that runs says more than a paragraph.
4. Use **only the blocks of this guide**, each for its own purpose. No page has a design of its own.
5. Every code block tells its **language**, every table has a **header**, every image has an **alt text**.
6. Never edit a generated page: edit its **source** and build it again.

## The parts of a page

| Order | Part | Rules |
| --- | --- | --- |
| 1 | Title (`#`) | One per page, 1 to 4 words, says what the page is about: "Refunds", not "How to work with refunds". Same words as in the navigation |
| 2 | Lead | One sentence, 40 to 260 characters, right below the title. In markdown a quote (`> ...`), in generated html `<p class="lead">`. Says what the reader can do or find here |
| 3 | Facts (optional) | A table without a header, for a library or tool: Kind, Layer, Project, Platform. At most 6 rows |
| 4 | Introduction (optional) | At most 2 short paragraphs: what has to be known before the first example |
| 5 | Sections (`##`) | One topic each. The most common task first, details and exceptions last |
| 6 | Next steps (optional) | A list of at most 4 links |

Don't write a table of contents, a link to the page above or links to the previous and next page in markdown: the site adds them to every page. In a README, a link to the overview at the top is fine, the site leaves it out.

### Kinds of pages

| Kind | Sections, in this order |
| --- | --- |
| Start page of the documentation | Quick start (one example), Explore (a card per page), what it handles, limits |
| Topic ("Resizing", "Refunds") | A section per task, with examples. Limits and errors last |
| Step by step guide | Numbered sections (`## 1. Install`), one action each, with what the reader sees when it worked |
| README of a library or tool | Purpose, Quick start, Contents or options, Configuration, Related |
| Reference | Generated from the comments in the code: a filter, then a section per group of types |
| Results | Key figures, a chart, a table that sorts, where it was measured, how to run it |

## Text

- Write for a reader who knows programming but not this library. Explain or link a special term the first time.
- Short sentences, plain words, active voice: "The server picks the format", not "The format is picked by the server".
- One idea per paragraph, at most 4 lines. Use a list for 3 or more things of the same kind.
- Talk to the reader as "you". The library "does" things, it never "allows you to" do them.
- Leave out "simply", "just", "powerful", "easy" and everything else that doesn't inform.
- Names of types, members, files, options and values are `code`. Names of buttons and menus are **bold**.
- The first words of a list item can be bold when they name the item: "**Trim:** cuts the empty borders."
- Numbers have a unit and only as many digits as matter: "0.08 ms", "12 MB", "3 times faster".

### Only the current state

Write facts in the present tense. Leave these out of every page:

- "previously", "no longer", "new", "as before", "since version 3", "was renamed to"
- dates of changes, rounds of work, fixed bugs, plans
- old libraries and old numbers. A benchmark compares with alternatives that a reader can choose today

Notes for the developers of the repository (decisions, status, plans) are allowed in files that aren't published, never in a documentation page.

### Nothing private

No names of people, e-mail addresses, keys, passwords, internal servers or paths of a personal computer. Examples use `example.com`, `Shop` and other invented names, and read secrets from a key file.

## Headings

- Sentence case: "Set up a project". Never all capitals, never a full stop at the end.
- `##` for a section, `###` for a part of it or an example. Don't use a deeper level in a topic page, and never skip one.
- A heading makes sense alone: it's shown in "On this page" and in the search.
- Numbers only for steps that are done in order.
- No icons or emoji in headings.
- Don't change a heading without a reason: links point at it.

## Blocks

| Block | Use it for | Markdown | Html |
| --- | --- | --- | --- |
| Example | A task with its code and result | `###` + text + code + result | `<section class="ex" id="...">` |
| Code | Everything that is typed or stored | A fence with a language | `<div class="code">` with `<span class="code-lang">` |
| Output | What a program prints | A fence with `text` | `<pre class="out">` with `<span class="out-label">` |
| Tabs | The same thing in several variants | A bold label above each variant | `<div class="tabs">` |
| Callout | What the reader must not miss | `> [!NOTE]` | `<div class="callout c-note">` |
| Table | Things with the same properties | A table | `<div class="table"><table>` or `<div class="tbl-wrap"><table class="tbl">` |
| Figure | A result that can be seen | `![What it shows](img/name.png)` | `<figure class="fig">` in `<div class="gal">` |
| Card | A link to a page on a start page | A table with a link and a sentence | `<a class="card">` in `<div class="cards">` |
| Diagram | How parts are connected | A fence with `mermaid` | An svg |
| Chart | Numbers to compare | A table with the numbers | A bar chart with the same table behind a button |

### Example

1. A heading that names the task: "Refund a part".
2. One or two sentences, only if the code needs them.
3. The code: complete enough to paste, at most about 25 lines, only what the task needs.
4. The result: the output, the image or what happens.
5. Links to the members it uses, at the end.

Examples are run or compiled when the documentation is built, so they always work. Say it when one isn't.

### Code

- The language is always given: `csharp`, `js`, `json`, `sql`, `xml`, `html`, `css`, `glsl`, `powershell`, `bash`, `batch`, `text`. It's shown in the bar above the code.
- Lines are at most 110 characters, so they fit without scrolling. Break before an argument or an operator.
- Comments explain what isn't obvious, in lower case after the code, lined up when several follow each other.
- `...` marks what is left out. No line numbers, no prompt (`>` or `$`) in front of commands.
- One language and one file per block. Name the file in the text above or in a title.

### Tabs

- For variants of the same thing: languages, databases, operating systems. Never for different topics, never to hide something important.
- 2 to 6 tabs, 1 or 2 words each, in the same order on every page.
- The choice is remembered and changes every set of the same kind.

### Callouts

| Kind | For |
| --- | --- |
| `NOTE` | Good to know, nothing breaks without it |
| `TIP` | A better or shorter way |
| `IMPORTANT` | It doesn't work without this |
| `WARNING` | Data, money or security can be lost |

At most 3 sentences each, at most 3 on a page, never two in a row. The kind is the title: don't repeat it in the text.

### Tables

- Every table has a header, except the facts below the lead.
- The first column names the thing, the last one describes it. At most 5 columns: use a list of sections when more is needed.
- Cells have short phrases without a full stop at the end. Longer explanations go below the table.
- Numbers are aligned to the right, with the unit in the header.
- An empty cell has "—". Yes and no are words, not only a sign or a color.

### Figures

- Show what the text talks about, cut to what matters. No decoration.
- The alt text tells what is seen, the caption (one line) what to look at.
- Png or webp, at most 1600 pixels wide and 500 kB, shown at their real size or smaller. A click shows them in full size.
- Images that are compared have the same size and stand next to each other.
- Screenshots use the light theme, English, invented data, and no frame of the browser.
- A transparent image is shown on a checker pattern.

### Cards

- Only on start pages. A title, one sentence of at most 120 characters, and a picture or no picture for all cards of the page.
- The whole card is the link.

### Diagrams and charts

- A diagram has at most about 12 boxes with 1 to 4 words each, and reads from the left to the right or from the top down.
- A bar chart starts at zero, has one color for one series, and the value at the end of the bar.
- Color is never the only difference. The numbers of a chart can also be seen as a table.
- Results tell what was measured, on which computer, and which command repeats it.

## Look

The style sheet of the site is used for every page, so a page never has fonts, colors or sizes of its own. The generators of the repositories use the same style sheet: their `docs.css` is made from the one of the site by `HomeBuilder -PushStyle`, so it is changed in SysWeaver.Home (`srcWeb/site`, and `HomeBuilder/Assets/frame.css` for what only the pages in a repository have). The values:

| What | Light | Dark |
| --- | --- | --- |
| Background, panels, lines | `#ffffff`, `#f5f6f8`, `#dfe2e8` | `#14161a`, `#1b1e23`, `#2e333b` |
| Text, second text, labels | `#1c1f24`, `#5b6270`, `#69707f` | `#e8eaee`, `#a3aab6`, `#8b93a1` |
| Links and what is selected | `#1f6fcf` | `#5aa2f2` |
| Code background | `#f6f8fa` | `#0f1114` |
| Note, tip, important, warning | `#1f6fcf`, `#0a7a3a`, `#6f42c1`, `#96610a` | `#5aa2f2`, `#7ee2a8`, `#d2a8ff`, `#e8b45a` |

| What | Value |
| --- | --- |
| Fonts | The one of the system for text, the monospace one of the system for code |
| Title, section, part | 32 px, 23 px, 18 px |
| Lead, text, tables, small labels | 17 px, 15 px, 14 px, 12.5 px |
| Width | The content is at most 940 px, a line of text at most 780 px |
| Corners | 14 px for examples, 10 px for code, tables and callouts, 8 px for images |
| Borders | 1 px. No shadows in the text, no gradients, no colored backgrounds except callouts |

An html page with a layout of its own (a visual guide or a tool) keeps its layout, but uses these colors, fonts and sizes. Only presentations and demos fill the screen without the frame of the site.

## Behavior

- **Theme:** light and dark follow the system until the reader chooses. Every page is checked in both.
- **Phone:** everything works at 390 px. The page never scrolls sideways: wide code and tables scroll in their own box.
- **Keyboard:** everything that can be clicked can be reached with Tab and shows its focus. Tabs change with the arrow keys, `/` starts the search, Esc closes.
- **Code:** buttons to copy and to wrap long lines are in the bar above it. The choice to wrap is remembered.
- **Links:** to other pages of the documentation are relative (`refunds.md#limits`) and open in the same tab. The text of a link names its target, never "here" or a file name.
- **Sections:** every heading has an id and a link to itself. Ids are the heading in lower case with `-` between the words.
- **Images** below the first screen load when they are needed, and their size is given so that the text doesn't move.
- **Without scripts** the text, code and images can still be read. A live example shows an image until it runs.
- **Motion:** nothing moves on its own except what an example is about, and it stops with "reduce motion".
- **Print:** the frame, the buttons and the closed parts don't get in the way: everything is printed open.

## Files

- Everything is in `_docs`: pages at the top, images in `img`, styles and scripts in `assets`, sources in `src`. A README describes its own folder.
- Names are lower case with `-` between the words, and are short: `getting-started.md`. Images start with the name of the page: `resizing-reduce-1.png`.
- The start page is `README.md` in markdown and `index.html` in html.
- A generated html page has a markdown page with the same name and the same content, for reading in the repository.
- Markdown and html are UTF-8 with LF line endings.

## Before you are done

- [ ] The title, the lead and the navigation say the same thing.
- [ ] The first example works when it's pasted.
- [ ] Nothing about how it was before, nothing private.
- [ ] Every code block has a language, every image an alt text, every table a header.
- [ ] No heading in capitals, none skipped.
- [ ] The page was built again from its source, and looked at in light, dark and on a phone.
- [ ] `HomeBuilder -Style -Links -History` in SysWeaver.Home lists nothing new for the page.
