import DOMPurify from 'dompurify';
import { marked } from 'marked';

/**
 * Markdown → sanitized HTML. Loaded as its own chunk (marked + DOMPurify) by MarkdownViewer.
 *
 * Allowlist: only the tags and attributes a formatted text needs survive.
 * - No scripts, event handlers, forms, frames or embedded SVG/MathML.
 * - No `class`, `id`, `style` or `popover`: the app's own stylesheet applies here, so a file could
 *   otherwise draw over the app.
 * - No external requests: images and everything else that loads something (e.g. `background`) are
 *   removed, not just left unloaded, so a README cannot ping a tracker or show remote content.
 * - GFM task lists keep their checkboxes: `input` survives only as a disabled checkbox.
 * - Links open in a new tab without referrer/opener; only http(s) and mailto links are kept,
 *   relative links (which would point into the app) lose their href.
 */
const ALLOWED_TAGS = [
  'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'p', 'br', 'hr', 'div', 'span', 'blockquote', 'pre', 'code',
  'a', 'strong', 'b', 'em', 'i', 'u', 'del', 's', 'ins', 'mark', 'small', 'sub', 'sup', 'kbd', 'samp', 'var', 'abbr', 'q', 'cite',
  'ul', 'ol', 'li', 'dl', 'dt', 'dd', 'input', 'details', 'summary',
  'table', 'caption', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td',
];
const ALLOWED_ATTR = ['href', 'title', 'type', 'checked', 'start', 'open', 'align', 'colspan', 'rowspan'];
/** With the slashes: browsers resolve `https:/path` and `https:path` against the app's own address. */
const SAFE_HREF = /^(https?:\/\/|mailto:)/i;

let purify: ReturnType<typeof DOMPurify> | null = null;

function sanitizer() {
  if (purify) return purify;
  const p = DOMPurify(window);
  p.addHook('afterSanitizeAttributes', (node) => {
    if (node.tagName !== 'A') return;
    const href = node.getAttribute('href') ?? '';
    if (!SAFE_HREF.test(href.trim())) {
      node.removeAttribute('href');
      return;
    }
    node.setAttribute('target', '_blank');
    node.setAttribute('rel', 'noopener noreferrer');
  });
  purify = p;
  return p;
}

export function sanitizeHtml(html: string): string {
  const body = sanitizer().sanitize(html, {
    ALLOWED_TAGS,
    ALLOWED_ATTR,
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
    RETURN_DOM: true,
  }) as HTMLElement;
  for (const input of body.querySelectorAll('input')) {
    if (input.getAttribute('type')?.toLowerCase() !== 'checkbox') { input.remove(); continue; }
    for (const attr of [...input.attributes]) if (!['type', 'checked'].includes(attr.name)) input.removeAttribute(attr.name);
    input.setAttribute('disabled', '');
  }
  return body.innerHTML;
}

export function renderMarkdown(text: string): string {
  const html = marked.parse(text, { async: false, gfm: true, breaks: false });
  return sanitizeHtml(html);
}
