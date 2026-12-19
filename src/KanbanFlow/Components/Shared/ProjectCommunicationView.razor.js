// KF-38: size the sandboxed email frame to its content. The frame has allow-same-origin and no
// allow-scripts, so the page can read its height but the email itself cannot run code.
export function fitFrame(frame) {
  if (!frame) return;
  const fit = () => {
    try {
      const doc = frame.contentDocument;
      if (!doc || !doc.body) return;
      const height = Math.max(doc.body.scrollHeight, doc.documentElement ? doc.documentElement.scrollHeight : 0);
      frame.style.height = Math.min(Math.max(height + 16, 120), 4000) + "px";
    } catch {
      // A frame that cannot be read keeps its default height.
    }
  };
  frame.addEventListener("load", fit, { once: true });
  fit();
}
