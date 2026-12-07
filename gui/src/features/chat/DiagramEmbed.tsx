// Draws a diagram the assistant drew in this conversation. The MCP server's render_diagram draws the Mermaid the model
// wrote as SVG and stores it with the control plane; the answer names it in a `diagram` fenced block holding its id,
// and this reads it (GET /api/v1/chat/diagrams/{id}) and shows it as an image, so nothing in the markup runs. It only
// READS what was stored, so a re-opened conversation shows the same picture it showed live.

import { useQuery } from "@tanstack/react-query";
import { DownloadIcon } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Skeleton } from "@/components/ui/skeleton";
import { CorrelationError } from "../../components/CorrelationError";
import { isApiError } from "../../api/client";
import { chatApi } from "../../api/endpoints";
import { DIAGRAM_ID, diagramFileName, diagramImageSource, diagramWidth } from "./diagramImage";

/** Saves the SVG as a file through a link the browser downloads, released once the download has started. */
function download(svg: string, fileName: string) {
  const url = URL.createObjectURL(new Blob([svg], { type: "image/svg+xml" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = fileName;
  document.body.appendChild(link);
  link.click();
  link.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 0);
}

export function DiagramEmbed({ code }: { code: string }) {
  const diagramId = code.trim();
  const valid = DIAGRAM_ID.test(diagramId);
  const diagram = useQuery({
    queryKey: ["chat-diagram", diagramId],
    queryFn: () => chatApi.diagram(diagramId),
    enabled: valid,
    staleTime: Infinity,
  });

  if (!valid) {
    return (
      <p className="mb-3 text-xs text-destructive" data-testid="diagram-invalid">
        This answer referenced a diagram that could not be identified.
      </p>
    );
  }

  if (diagram.isLoading) {
    return <Skeleton className="mb-3 h-[200px] w-full rounded-md" />;
  }

  if (diagram.isError || !diagram.data) {
    if (isApiError(diagram.error) && diagram.error.status === 404) {
      return (
        <p className="mb-3 text-xs text-muted-foreground" data-testid="diagram-removed">
          This diagram is no longer kept: a diagram goes with the conversation it was drawn in. Ask for it again to draw
          it anew.
        </p>
      );
    }
    return (
      <div className="mb-3">
        {isApiError(diagram.error)
          ? <CorrelationError error={diagram.error} />
          : <p className="text-xs text-destructive">The diagram could not be loaded.</p>}
      </div>
    );
  }

  const { svg, title, kind } = diagram.data;
  const width = diagramWidth(svg);
  const name = title ?? `A ${kind} diagram`;
  return (
    <figure className="mb-3 flex flex-col gap-1.5" data-testid="diagram-embed">
      <div className="flex items-center justify-between gap-2">
        <figcaption className="min-w-0 truncate text-xs font-medium text-muted-foreground">{name}</figcaption>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          className="h-7 shrink-0 gap-1.5 px-2 text-xs"
          onClick={() => download(svg, diagramFileName(title, kind))}
        >
          <DownloadIcon className="size-3.5" aria-hidden />
          Download SVG
        </Button>
      </div>
      <img
        src={diagramImageSource(svg)}
        alt={name}
        className="block h-auto w-full rounded-md border border-border"
        style={width ? { maxWidth: `${width}px` } : undefined}
      />
    </figure>
  );
}
