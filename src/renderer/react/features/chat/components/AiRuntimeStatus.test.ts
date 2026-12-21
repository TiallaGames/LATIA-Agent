// @vitest-environment jsdom

import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { AiRuntimeStatus } from "./AiRuntimeStatus";

describe("AiRuntimeStatus", () => {
  it("renders a connecting placeholder before the runtime status arrives", () => {
    const html = renderToStaticMarkup(createElement(AiRuntimeStatus));
    expect(html).toContain("cy-ai-runtime-status");
    expect(html).toContain("is-connecting");
    expect(html).toContain("<button");
  });
});
