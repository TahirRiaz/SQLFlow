import { useState } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { KeyRound, Loader2, Network, Play, RefreshCw } from "lucide-react";
import { toast } from "sonner";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { isApiError } from "../../api/client";
import { repoApi, repoSourceApi } from "../../api/endpoints";
import { useAuth } from "../../auth/AuthContext";
import type { PipelineSummary, RepoTree, RepoTreeEntry } from "../../api/types";
import { CorrelationError } from "../../components/CorrelationError";
import { DetailHeaderCard } from "../../components/DetailHeaderCard";
import { DetailPair } from "../../components/DetailPair";
import { EmptyState } from "../../components/EmptyState";
import { Mono } from "../../components/Mono";
import { Page } from "../../components/Page";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { RelativeTime } from "../../components/RelativeTime";
import { RichTooltip } from "../../components/RichTooltip";
import { SearchInput } from "../../components/SearchInput";
import { TruncatedText } from "../../components/TruncatedText";
import { useTabTitle } from "../../layout/workbench/TabsContext";
import { fetchAllPipelines } from "../pipelines/fetchAllPipelines";
import { groupByProject, pipelineMatches, ProjectGroup } from "../pipelines/ProjectGroup";
import { projectOf } from "./project";
import { TriggerRunDialog } from "../runs/TriggerRunDialog";
import { useFollowSyncTrace, useSyncTracePanel } from "./useSyncTracePanel";
import { GitCredentialChip } from "./GitCredentialChip";
import { useRepoAccessCheck } from "./useRepoAccessCheck";
import { useRepoFileWindow } from "./RepoFileWindow";
import { announceSyncOutcome, repoSourcesRefetchInterval } from "./syncOutcome";
import { syncModeDetail, syncModeText, syncNowConfirmText, syncNowMoves } from "./autoSync";

/** The most repos/sources a single control plane realistically holds; one page covers the by-name lookup. */
const SOURCE_LOOKUP_CAP = 200;

/** One top-level folder of a repository: the pipelines the catalog imported from it, and the files under it that are
 * not registered flows (SQL scripts, docs, flows the source excludes). */
interface RepoFolder {
  project: string;
  pipelines: PipelineSummary[];
  files: RepoTreeEntry[];
  /** Every folder path under this project, so one holding nothing still appears in its tree. */
  folders: string[];
  /** Whether a search narrowed the folder to the rows that matched, rather than keeping it whole for its name. */
  narrowed: boolean;
}

/**
 * The pipelines the branch still holds the file of, and the ones it does not.
 *
 * The repository is the source of truth for what a repo contains. The two halves of this page do not come from it at
 * the same speed: the content listing is read from the branch on every request, while the catalog only moves when a
 * sync runs. Between a rename or a delete and the next sync, the catalog therefore still holds a pipeline whose file
 * is gone, and the file that replaced it is not registered yet. Rendering both shows one flow twice, once under the
 * name it no longer has and once as a plain file, with nothing to say which is real.
 *
 * So a pipeline whose file is not on the branch is not rendered. The catalog holds it only until the next sync
 * retires it, and a row for a file that does not exist is not something this page should draw.
 *
 * It is only safe to conclude a file is absent when the listing covers the whole branch: a repo with no readable
 * listing, or one clipped at the server's cap, tells us nothing about what it left out, and there every pipeline is
 * kept exactly as before.
 */
function onBranch(
  pipelines: PipelineSummary[], tree: RepoTree | undefined,
): { live: PipelineSummary[]; gone: PipelineSummary[] } {
  if (tree === undefined || tree.truncated) {
    return { live: pipelines, gone: [] };
  }
  const files = new Set(tree.entries.filter((e) => !e.isFolder).map((e) => e.path));
  return {
    live: pipelines.filter((p) => files.has(p.relativePath)),
    gone: pipelines.filter((p) => !files.has(p.relativePath)),
  };
}

/**
 * The repo's folder outline: every top-level folder the REPOSITORY holds, not only the ones the catalog imported a
 * flow from. The catalog knows only the flow files a sync selected, so a folder of SQL scripts or of excluded flows
 * would otherwise be invisible here even though it is part of the repo. The two are merged by project (root folder):
 * the pipelines come from the catalog (with their kind, wave, and active state), the rest of the folder from the
 * repo's own content listing. With no listing available the outline degrades to exactly what it was before, the
 * projects that hold pipelines.
 */
function foldersOf(pipelines: PipelineSummary[], tree: RepoTree | undefined): RepoFolder[] {
  const byProject = new Map<string, RepoFolder>();
  const folderFor = (project: string): RepoFolder => {
    const existing = byProject.get(project);
    if (existing !== undefined) {
      return existing;
    }
    const created: RepoFolder = { project, pipelines: [], files: [], folders: [], narrowed: false };
    byProject.set(project, created);
    return created;
  };

  for (const [project, rows] of groupByProject(pipelines)) {
    folderFor(project).pipelines = rows;
  }

  if (tree !== undefined) {
    const registered = new Set(pipelines.map((p) => p.relativePath));
    for (const entry of tree.entries) {
      if (entry.isFolder) {
        // A top-level folder anchors a project even when nothing under it was imported; a deeper one is carried into
        // that project so its tree can show it even when it holds nothing that appears in any path.
        if (entry.path.includes("/")) {
          folderFor(projectOf(entry.path)).folders.push(entry.path);
        } else {
          folderFor(entry.path);
        }
        continue;
      }
      if (registered.has(entry.path)) {
        continue;
      }
      folderFor(projectOf(entry.path)).files.push(entry);
    }
  }

  return [...byProject.values()].sort((a, b) => a.project.localeCompare(b.project));
}

/** The folders whose name, pipelines, or files match the search. A folder matched by name keeps all of its contents,
 * which stay shut under it since none of them is what matched; otherwise only the matching rows survive, opened onto,
 * and a folder left with nothing drops out. */
function matchingFolders(folders: RepoFolder[], needle: string): RepoFolder[] {
  if (needle === "") {
    return folders;
  }
  return folders
    .map((folder) => folder.project.toLowerCase().includes(needle)
      ? folder
      : {
        project: folder.project,
        pipelines: folder.pipelines.filter((p) => pipelineMatches(p, needle)),
        files: folder.files.filter((f) => f.path.toLowerCase().includes(needle)),
        // A search narrows a folder to what matched, so an empty folder is not carried into the result.
        folders: [],
        narrowed: true,
      })
    .filter((folder) => folder.pipelines.length > 0 || folder.files.length > 0);
}

/** The repo's folders, each a collapsible card of its pipelines and its other files. A click on a flow or a file shows
 * its code in the code window, which opens a flow's page from there. A project that contains a batch flow (flowType:
 * batch) can be run as a unit: the batch executes its members in lineage wave order, so "Run project" triggers that
 * ordered run. */
function RepoProjects({
  repoId, filter, onRunBatch,
}: {
  repoId: string;
  filter: string;
  onRunBatch: (repoId: string, flowName: string) => void;
}) {
  const codeWindow = useRepoFileWindow();

  // Every page of the repo's flows, not just the first: the API clamps a page at 200 rows, so a single request drops
  // whole project folders off the end of the alphabet with nothing on screen to say so.
  const query = useQuery({
    queryKey: ["pipelines", "by-repo-grouped", repoId],
    queryFn: () => fetchAllPipelines({ repoId }),
  });

  // What the repository itself holds. A repo with no git source and no reachable root path cannot be listed, which is
  // a 400 rather than a fault: it is reported under the outline and the catalog-derived projects still render, so a
  // retry loop would buy nothing.
  const treeQuery = useQuery({
    queryKey: ["repos", "tree", repoId],
    queryFn: () => repoApi.tree(repoId),
    retry: false,
  });

  if (query.isError) {
    return isApiError(query.error)
      ? <CorrelationError error={query.error} />
      : <p className="text-[13px] text-destructive">{String(query.error)}</p>;
  }

  const result = query.data;
  if (result === undefined) {
    return <Skeleton className="h-28 w-full rounded-lg" />;
  }

  // The branch decides what this repo holds. A pipeline the catalog still lists whose file is not on the branch is
  // left out, so a rename in flight never draws the same flow twice, once stale and once as the file replacing it.
  const { live: pipelines, gone } = onBranch(result.items, treeQuery.data);
  const folders = foldersOf(pipelines, treeQuery.data);

  // A flow's file is shown as a file is, with the flow's page a click away in the window.
  const openPipeline = (pipelineId: string) => {
    const pipeline = pipelines.find((p) => p.id === pipelineId);
    if (pipeline !== undefined) {
      codeWindow.open({ repoId, path: pipeline.relativePath, pipeline: { id: pipeline.id, name: pipeline.name } });
    }
  };
  const openFile = (file: RepoTreeEntry) => codeWindow.open({ repoId, path: file.path, pipeline: null });

  // Left out rather than silently dropped: a reader whose flow is missing from the outline is told the catalog has
  // not caught up with the branch yet, instead of being left to wonder where the pipeline went.
  const goneNote = gone.length > 0 && (
    <p className="text-xs text-muted-foreground" data-testid="repo-pipelines-not-on-branch">
      {gone.length === 1
        ? `1 pipeline the catalog imported (${gone[0].name}) is no longer on this branch and is not listed. `
        : `${gone.length} pipelines the catalog imported are no longer on this branch and are not listed. `}
      The next sync retires them.
    </p>
  );

  // Why the outline can be thinner than the repository: said once, under the folders, rather than left to be guessed.
  const treeNote = treeQuery.isError && (
    <p className="text-xs text-muted-foreground" data-testid="repo-tree-unavailable">
      {`Repository contents unavailable (${isApiError(treeQuery.error) ? treeQuery.error.detail ?? treeQuery.error.title : String(treeQuery.error)}). `}
      Listing only the folders the catalog imported flows from.
    </p>
  );

  if (folders.length === 0) {
    return (
      <div className="flex flex-col gap-2">
        <EmptyState
          title="No pipelines yet"
          description="They appear here after a sync imports the selected flows from git."
          data-testid="repo-no-pipelines"
        />
        {goneNote}
      {treeNote}
      </div>
    );
  }

  const needle = filter.trim().toLowerCase();
  const matches = matchingFolders(folders, needle);

  // Only reachable on an estate past the sweep's cap; says so rather than quietly showing a partial tree.
  const cappedNote = result.capped && (
    <p className="text-xs text-warning" data-testid="repo-pipelines-capped">
      Showing the first {pipelines.length.toLocaleString()} of {result.total.toLocaleString()} pipelines. Narrow with
      the search above to see the rest.
    </p>
  );

  // The same statement for the content listing: a repository past the listing cap is reported partial, never silently
  // clipped into an outline that reads as complete.
  const treeCappedNote = treeQuery.data?.truncated === true && (
    <p className="text-xs text-warning" data-testid="repo-tree-capped">
      This repository holds more files than one listing returns, so some folders may be incomplete.
    </p>
  );

  if (matches.length === 0) {
    return (
      <div className="flex flex-col gap-2">
        {cappedNote}
        {treeCappedNote}
        <EmptyState
          title="No matches"
          description={`Nothing matches "${filter.trim()}". Search by name, path, kind, or project.`}
          data-testid="repo-no-matches"
        />
        {goneNote}
      {treeNote}
      </div>
    );
  }

  return (
    <div className="flex flex-col gap-2" data-testid="repo-projects">
      {cappedNote}
      {treeCappedNote}
      {matches.map((folder) => (
        <ProjectGroup
          key={folder.project}
          project={folder.project}
          rows={folder.pipelines}
          files={folder.files}
          folders={folder.folders}
          repoId={repoId}
          filtered={folder.narrowed}
          defaultOpen={needle !== ""}
          onOpen={openPipeline}
          onOpenFile={openFile}
          onRunBatch={onRunBatch}
        />
      ))}
      {goneNote}
      {treeNote}
    </div>
  );
}

/** One repo: its sync facts, quick actions (lineage graph, trigger run), and its pipelines. */
export default function RepoDetailPage() {
  const { repoId = "" } = useParams();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const openSyncTrace = useSyncTracePanel();
  const followSyncTrace = useFollowSyncTrace();
  const [triggerOpen, setTriggerOpen] = useState(false);
  const [runBatchFlow, setRunBatchFlow] = useState<string | null>(null);
  const [pipelineFilter, setPipelineFilter] = useState("");
  const [confirmSync, setConfirmSync] = useState(false);
  // Syncing and starting runs take the operate scope; testing a remote's access with the deployment's credentials is an
  // admin's, as registering the source is. A viewer reads the repository without those buttons.
  const { hasScope } = useAuth();
  const canOperate = hasScope("operate");
  const canAdmin = hasScope("admin");

  const repoQuery = useQuery({
    queryKey: ["repos", "detail", repoId],
    queryFn: () => repoApi.getById(repoId),
    enabled: repoId !== "",
  });

  const repo = repoQuery.data;

  // The workbench tab reads the repo's name once it is known, instead of the generic route title.
  useTabTitle(repo?.name);

  // The git source that drives this repo's auto-sync, matched by name (a repo synced by the CLI has none). Small
  // collection, so one page is fetched and the lookup happens client-side.
  const sourcesQuery = useQuery({
    queryKey: ["repo-sources", "list", SOURCE_LOOKUP_CAP],
    queryFn: () => repoSourceApi.list({ page: 1, pageSize: SOURCE_LOOKUP_CAP }),
    refetchInterval: (query) => repoSourcesRefetchInterval(query.state.data),
  });
  const source = repo === undefined
    ? undefined
    : sourcesQuery.data?.items.find((s) => s.name === repo.name);

  // The control plane answers a sync-now once the sync has happened, so the button spins for as long as the sync
  // takes, and a sync still running when the server stopped waiting keeps it spinning through the source's state.
  const syncNow = useMutation({
    mutationFn: (id: string) => repoSourceApi.syncNow(id),
    onSuccess: (synced) => {
      announceSyncOutcome(synced);
      void queryClient.invalidateQueries({ queryKey: ["repo-sources"] });
      void queryClient.invalidateQueries({ queryKey: ["repos"] });
    },
    onError: (error) =>
      toast.error(isApiError(error) ? error.detail ?? error.title : String(error)),
  });

  // Reads the source's branch tip with its credential through the sync's own path, and says which credential that was.
  const accessCheck = useRepoAccessCheck();

  // A CLI/local-path repo has no git source for the background sync to poll, so it is re-synced inline from its
  // recorded root path (connected: the derived lineage tier reads the live database). On success the pipeline and
  // lineage views are refreshed so the new waves/edges show without a manual reload.
  const syncLocal = useMutation({
    mutationFn: (id: string) => repoApi.syncLocal(id),
    onSuccess: (result) => {
      const message = `Synced: ${result.pipelinesAdded} added, ${result.pipelinesUpdated} updated, `
        + `${result.objects} objects, ${result.edges} edges, ${result.waves} waves`
        + `${result.connected ? " (connected)" : ""}`
        + `${result.warnings.length > 0 ? `; ${result.warnings.length} warning(s)` : ""}`;
      if (result.connected) {
        toast.success(message);
      } else {
        toast.warning(message);
      }
      void queryClient.invalidateQueries({ queryKey: ["repos"] });
      void queryClient.invalidateQueries({ queryKey: ["pipelines"] });
      void queryClient.invalidateQueries({ queryKey: ["lineage-waves"] });
      void queryClient.invalidateQueries({ queryKey: ["lineage-object-edges"] });
    },
    onError: (error) =>
      toast.error(isApiError(error) ? error.detail ?? error.title : String(error)),
  });

  if (repoQuery.isError) {
    return isApiError(repoQuery.error)
      ? <CorrelationError error={repoQuery.error} />
      : <p className="text-[13px] text-destructive">{String(repoQuery.error)}</p>;
  }

  return (
    <Page data-testid="page-repo-detail">
      {repo === undefined ? (
        <Card className="gap-0 rounded-lg p-4">
          <div className="flex flex-col gap-2">
            <Skeleton className="h-7 w-72" />
            <Skeleton className="h-4 w-[60%]" />
            <Skeleton className="h-4 w-[40%]" />
          </div>
        </Card>
      ) : (
        <DetailHeaderCard
          title={repo.name}
          badges={source !== undefined && (
            source.lastError !== null ? (
              <Tooltip>
                <TooltipTrigger asChild>
                  <button
                    type="button"
                    onClick={() => openSyncTrace(source.id, repo.name)}
                    className="cursor-pointer"
                    data-testid="repo-source-error"
                  >
                    <Badge variant="destructive">sync error</Badge>
                  </button>
                </TooltipTrigger>
                <TooltipContent className="max-w-lg break-words">
                  {source.lastError}
                  <span className="mt-1 block text-muted-foreground">Click to open the sync trace.</span>
                </TooltipContent>
              </Tooltip>
            ) : (
              <Badge variant="outline" className="border-success/50 text-success">synced</Badge>
            )
          )}
          actions={(
            <>
              {canOperate && (source !== undefined ? (
                <Button
                  variant="outline"
                  size="sm"
                  disabled={!source.enabled || syncNow.isPending || source.syncPending}
                  onClick={() => {
                    // A repository that syncs only on request holds its commit on purpose: moving it to the tip is confirmed.
                    if (syncNowMoves(source)) {
                      setConfirmSync(true);
                    } else {
                      syncNow.mutate(source.id);
                      followSyncTrace(source.id, repo.name);
                    }
                  }}
                  data-testid="repo-sync-now"
                >
                  {syncNow.isPending || source.syncPending ? <Loader2 className="animate-spin" /> : <RefreshCw />}
                  {syncNow.isPending || source.syncPending ? "Syncing" : "Sync now"}
                </Button>
              ) : repo.rootPath ? (
                <Tooltip>
                  <TooltipTrigger asChild>
                    <span>
                      <Button
                        variant="outline"
                        size="sm"
                        disabled={syncLocal.isPending}
                        onClick={() => syncLocal.mutate(repoId)}
                        data-testid="repo-sync-local"
                      >
                        {syncLocal.isPending ? <Loader2 className="animate-spin" /> : <RefreshCw />}
                        {syncLocal.isPending ? "Syncing..." : "Sync now"}
                      </Button>
                    </span>
                  </TooltipTrigger>
                  <TooltipContent className="max-w-sm">
                    {`Re-sync from ${repo.rootPath} (connected: reads the live database for object lineage)`}
                  </TooltipContent>
                </Tooltip>
              ) : null)}
              {canAdmin && source?.remoteUrl != null && (
                <Button
                  variant="outline"
                  size="sm"
                  disabled={accessCheck.isPending}
                  onClick={() => {
                    const remoteUrl = source.remoteUrl;
                    if (remoteUrl == null) {
                      return;
                    }

                    accessCheck.mutate(
                      {
                        remoteUrl,
                        branch: source.branch,
                        credentialReference: source.credentialReference,
                        credentialUsername: source.credentialUsername,
                      },
                      {
                        onSuccess: (access) =>
                          toast.success(`Read ${access.commitSha.slice(0, 10)} on ${access.branch} with ${access.credential.summary}.`),
                        onError: (error) =>
                          toast.error(isApiError(error) ? error.detail ?? error.title : String(error)),
                      },
                    );
                  }}
                  data-testid="repo-check-access"
                >
                  {accessCheck.isPending ? <Loader2 className="animate-spin" /> : <KeyRound />}
                  Test access
                </Button>
              )}
              <Button
                variant="outline"
                size="sm"
                onClick={() => navigate(`/lineage?repoId=${repoId}`)}
                data-testid="repo-lineage-graph"
              >
                <Network />
                Lineage graph
              </Button>
              {canOperate && (
                <Button size="sm" onClick={() => setTriggerOpen(true)} data-testid="open-trigger-run">
                  <Play />
                  Trigger run
                </Button>
              )}
            </>
          )}
        >
          {/* URL and root path are the two values long enough to wrap over several lines and push the rest of the
              grid down, so they clip to one line and carry the full string in a tooltip and on the clipboard. */}
          <DetailPair label="Remote URL">
            <TruncatedText text={repo.remoteUrl} mono copy copyTestId="copy-remote-url" />
          </DetailPair>
          <DetailPair label="Root path">
            <TruncatedText text={repo.rootPath} mono copy copyTestId="copy-root-path" />
          </DetailPair>
          <DetailPair label="Branch">{source?.branch ?? "-"}</DetailPair>
          <DetailPair label="Sync">
            {source === undefined ? "manual (CLI)" : (
              <RichTooltip title="How it syncs" body={syncModeDetail(source)}>
                <span data-testid="repo-sync-mode">{syncModeText(source)}</span>
              </RichTooltip>
            )}
          </DetailPair>
          <DetailPair label="Synced commit">
            <Mono>{source?.lastSyncedSha?.slice(0, 10) ?? "-"}</Mono>
          </DetailPair>
          <DetailPair label="Credential">
            {source === undefined ? "-" : (
              <span className="inline-flex max-w-full items-center gap-1.5">
                <GitCredentialChip credential={source.credential} testId="repo-credential" />
                {source.credentialReference != null && (
                  <TruncatedText
                    text={`${source.credentialReference}${source.credentialUsername ? ` (${source.credentialUsername})` : ""}`}
                    mono
                    maxWidth={260}
                  />
                )}
              </span>
            )}
          </DetailPair>
          <DetailPair label="First seen"><RelativeTime value={repo.firstSeenUtc} absolute /></DetailPair>
          <DetailPair label="Last sync"><RelativeTime value={repo.lastSyncUtc} absolute /></DetailPair>
        </DetailHeaderCard>
      )}

      <div className="flex flex-col gap-3">
        {/* The heading sits on its own line above the search, like every other section on the estate, so the
            search box starts at the left edge of its row exactly as the filter row does on every other page. */}
        <h2 className="text-base font-medium">Projects</h2>
        <SearchInput
          value={pipelineFilter}
          onChange={setPipelineFilter}
          placeholder="Search by name, path, kind, project"
          label="Search pipelines"
          testId="repo-pipeline-search"
        />
        <RepoProjects
          repoId={repoId}
          filter={pipelineFilter}
          onRunBatch={(_repoId, flowName) => setRunBatchFlow(flowName)}
        />
      </div>

      {triggerOpen && <TriggerRunDialog open onClose={() => setTriggerOpen(false)} repoId={repoId} />}
      {runBatchFlow !== null && (
        <TriggerRunDialog
          open
          onClose={() => setRunBatchFlow(null)}
          repoId={repoId}
          flowName={runBatchFlow}
        />
      )}
      <ConfirmDialog
        open={confirmSync && source !== undefined}
        title="Move to the tip of its branch"
        message={source === undefined ? "" : syncNowConfirmText(source)}
        confirmLabel="Sync now"
        onConfirm={() => {
          setConfirmSync(false);
          if (source !== undefined && repo !== undefined) {
            syncNow.mutate(source.id);
            followSyncTrace(source.id, repo.name);
          }
        }}
        onClose={() => setConfirmSync(false)}
      />
    </Page>
  );
}
