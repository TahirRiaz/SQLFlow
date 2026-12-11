import { useCallback, useMemo } from "react";
import { useSearchParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Loader2, RefreshCw } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { isApiError } from "../../api/client";
import { repoSourceApi } from "../../api/endpoints";
import { useAuth } from "../../auth/AuthContext";
import { Page } from "../../components/Page";
import { PageHeader } from "../../components/PageHeader";
import { SubscriberDetails } from "../subscribers/SubscriberDetails";
import { CatalogTree } from "./CatalogTree";
import { FlowDetailsPanel } from "./FlowDetailsPanel";
import { ObjectDetailsPanel } from "./ObjectDetailsPanel";
import { ancestorIds, decodeNodeId, encodeNodeId, type CatalogNode } from "./nodeIds";

const SOURCE_FETCH_CAP = 200;
const RECOMPUTE_POLL_MS = 2000;
const RECOMPUTE_TIMEOUT_MS = 120000;

const delay = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/** The connection a database, schema or kind node of an unknown database groups by; null for any other node. */
function unknownDatabaseConnection(node: CatalogNode): string | null {
  return (node.type === "database" || node.type === "schema" || node.type === "kind") && node.database === null
    ? node.connection
    : null;
}

/**
 * The catalog: an explorer-style tree over every object and flow the catalog knows (discovered from the flow
 * YAML and the lineage analysis), with a details panel per node. The selected node lives in the URL as
 * ?node=<id> so any node is deep-linkable and back/forward navigation walks the selection history.
 */
export default function CatalogPage() {
  const [searchParams, setSearchParams] = useSearchParams();
  const selectedId = searchParams.get("node");
  const selectedNode = useMemo(() => (selectedId === null ? null : decodeNodeId(selectedId)), [selectedId]);

  const queryClient = useQueryClient();

  // The catalog is built by the managed sync of the registered git sources, so "recompute" forces each enabled
  // source to re-sync now (a full lineage recompute, including the object body/column enrichment). The control plane
  // answers each sync-now once its sync has happened; a sync still running when the server stopped waiting is followed
  // through the source's syncPending, so the refresh below reads the recomputed catalog rather than the stale one.
  const sourcesQuery = useQuery({
    queryKey: ["repo-sources", "list", SOURCE_FETCH_CAP],
    queryFn: () => repoSourceApi.list({ page: 1, pageSize: SOURCE_FETCH_CAP }),
  });

  // A recompute syncs every source now, which takes the operate scope; a viewer browses the catalog without it.
  const canOperate = useAuth().hasScope("operate");
  const recompute = useMutation({
    mutationFn: async () => {
      const sources = (sourcesQuery.data?.items ?? []).filter((source) => source.enabled);
      if (sources.length === 0) {
        throw new Error("No enabled git source to recompute. Register or enable one on the Repos page first.");
      }

      const synced = await Promise.all(sources.map((source) => repoSourceApi.syncNow(source.id)));

      // Bounded, so a sync that never ends cannot hold the page.
      let pending = new Set(synced.filter((source) => source.syncPending).map((source) => source.id));
      const deadline = Date.now() + RECOMPUTE_TIMEOUT_MS;
      while (pending.size > 0 && Date.now() < deadline) {
        await delay(RECOMPUTE_POLL_MS);
        const latest = await repoSourceApi.list({ page: 1, pageSize: SOURCE_FETCH_CAP });
        pending = new Set(latest.items.filter((item) => pending.has(item.id) && item.syncPending).map((item) => item.id));
      }

      return sources.length;
    },
    onSuccess: (count) => {
      toast.success(`Recompute complete for ${count} source${count === 1 ? "" : "s"}.`);
      void queryClient.invalidateQueries();
    },
    onError: (error) =>
      toast.error(isApiError(error)
        ? error.detail ?? error.title
        : error instanceof Error ? error.message : String(error)),
  });

  // The tree starts with the roots open, plus the deep-linked node's ancestor chain so it is visible.
  const initialExpanded = useMemo(() => {
    const roots = [
      encodeNodeId({ type: "databasesRoot" }),
      encodeNodeId({ type: "sourcesRoot" }),
      encodeNodeId({ type: "flowsRoot" }),
    ];
    return selectedNode === null ? roots : [...new Set([...roots, ...ancestorIds(selectedNode)])];
    // Intentionally computed once per mount from the URL at that moment; later selection changes only add
    // to the user's own expansion via the tree's controlled state.
  }, []);

  const onSelect = useCallback((id: string) => {
    setSearchParams((current) => {
      const next = new URLSearchParams(current);
      next.set("node", id);
      return next;
    });
  }, [setSearchParams]);

  return (
    <Page data-testid="page-catalog">
      <PageHeader
        title="Catalog"
        subtitle="Every object and flow discovered from the flow YAML and the lineage analysis, as a browsable tree."
        actions={canOperate ? (
          <Tooltip>
            <TooltipTrigger asChild>
              <span>
                <Button
                  variant="outline"
                  size="sm"
                  onClick={() => recompute.mutate()}
                  disabled={recompute.isPending || sourcesQuery.data === undefined}
                  data-testid="catalog-recompute"
                >
                  {recompute.isPending ? <Loader2 className="animate-spin" /> : <RefreshCw />}
                  {recompute.isPending ? "Recomputing…" : "Recompute lineage"}
                </Button>
              </span>
            </TooltipTrigger>
            <TooltipContent className="max-w-xs">
              Re-sync every enabled git source now and recompute lineage, filling object code and columns from
              the run history. Refreshes when the sync completes.
            </TooltipContent>
          </Tooltip>
        ) : undefined}
      />

      {/* The explorer surface: a fixed-width tree column beside the scrollable details area. */}
      <div className="flex flex-col overflow-hidden rounded-lg border bg-card md:flex-row">
        <div className="max-h-80 shrink-0 overflow-y-auto border-b p-2 md:max-h-[calc(100vh-220px)] md:min-h-80 md:w-80 md:border-b-0 md:border-r">
          <CatalogTree selectedId={selectedId} onSelect={onSelect} initialExpanded={initialExpanded} />
        </div>
        <div className="min-h-80 min-w-0 flex-1 overflow-y-auto p-4 md:max-h-[calc(100vh-220px)]">
          {selectedNode === null && (
            <p className="text-[13px] text-muted-foreground" data-testid="catalog-details-placeholder">
              Select an object, a flow, or a subscriber in the tree to see its details: overview, columns, code,
              the relationships extracted from the SQL, and who consumes it.
            </p>
          )}
          {selectedNode !== null && selectedNode.type === "object" && (
            <ObjectDetailsPanel objectKey={selectedNode.objectKey} />
          )}
          {selectedNode !== null && selectedNode.type === "flow" && (
            <FlowDetailsPanel repoId={selectedNode.repoId} pipelineId={selectedNode.pipelineId} />
          )}
          {selectedNode !== null && selectedNode.type === "subscriber" && (
            <SubscriberDetails subscriberKey={selectedNode.key} />
          )}
          {selectedNode !== null && unknownDatabaseConnection(selectedNode) !== null && (
            <div className="flex flex-col gap-2 text-[13px] text-muted-foreground" data-testid="catalog-details-unknown-database">
              <p>
                Objects reached through{" "}
                <code className="font-mono text-foreground">{unknownDatabaseConnection(selectedNode)}</code>
                {" "}whose database the sync could not work out. A two-part name (schema and object) is completed with the
                connection&apos;s own database: its Initial Catalog, or the database it opens when the sync connects.
              </p>
              <p>
                Either the control plane could not resolve this connection when it synced, or the connection names no
                database. Set the database on the connection, or write these objects&apos; names with their database; the
                sync&apos;s activity names the connection in a warning.
              </p>
            </div>
          )}
          {selectedNode !== null && selectedNode.type !== "object" && selectedNode.type !== "flow"
            && selectedNode.type !== "subscriber" && unknownDatabaseConnection(selectedNode) === null && (
            <p className="text-[13px] text-muted-foreground" data-testid="catalog-details-folder">
              This is a grouping level. Expand it in the tree and select an object, a flow, or a subscriber for
              details.
            </p>
          )}
        </div>
      </div>
    </Page>
  );
}
