// Just enough of a DOM for `react-dom/client` to mount components that render nothing: no page, no events, no layout.

type Stub = Record<string, unknown>;

const nothing = (): null => null;

function node(nodeType: number, nodeName: string): Stub {
  return {
    nodeType,
    nodeName,
    tagName: nodeName,
    namespaceURI: "http://www.w3.org/1999/xhtml",
    childNodes: [],
    firstChild: null,
    lastChild: null,
    textContent: "",
    style: {},
    addEventListener: nothing,
    removeEventListener: nothing,
    appendChild: nothing,
    removeChild: nothing,
    insertBefore: nothing,
    getAttribute: nothing,
    setAttribute: nothing,
    removeAttribute: nothing,
  };
}

const body = node(1, "BODY");
const page: Stub = {
  ...node(9, "#document"),
  documentElement: node(1, "HTML"),
  body,
  activeElement: body,
  defaultView: globalThis,
};
page.createElement = (name: string) => ({
  ...node(1, name),
  ownerDocument: page,
});

Object.assign(globalThis, {
  window: globalThis,
  document: page,
  HTMLIFrameElement: function HTMLIFrameElement() {},
  getSelection: nothing,
});

/** An element to mount a root on. */
export function container(): Element {
  return { ...node(1, "DIV"), ownerDocument: page } as unknown as Element;
}
