import { useMemo, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import { ChevronRight, KeyRound, Loader2, Pencil, RefreshCw, Trash2 } from "lucide-react";
import { toast } from "sonner";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { isApiError } from "../../api/client";
import { repoApi, repoSourceApi } from "../../api/endpoints";
import { useAuth } from "../../auth/AuthContext";
import type { Repo, RepoSource } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { CorrelationError } from "../../components/CorrelationError";
import { DataTable, type Column } from "../../components/DataTable";
import { Mono } from "../../components/Mono";
import { Page } from "../../components/Page";
import { PageHeader } from "../../components/PageHeader";
import { RelativeTime } from "../../components/RelativeTime";
import { RichTooltip } from "../../components/RichTooltip";
import { CopyButton } from "../../components/CopyButton";
import { syncModeDetail, syncModeText, syncNowConfirmText, syncNowMoves, syncsOnRequest } from "./autoSync";
import { GitCredentialGlyph } from "./GitCredentialChip";
import { GitCredentialsSheet } from "./GitCredentialsSheet";
import { RegisterSourceDialog } from "./RegisterSourceDialog";
import { RepoDeleteDialog } from "./RepoDeleteDialog";
import { useFollowSyncTrace, useSyncTracePanel } from "./useSyncTracePanel";
import { announceSyncOutcome, repoSourcesRefetchInterval } from "./syncOutcome";

// Repos and their git sources are two facets of one thing, joined by name: a source is the git registration that
// drives auto-sync; a repo is what a sync produced (its pipelines and lineage). One list shows both so a source
// registered but not yet synced, a repo synced by the CLI with no source, and the common managed case all read as
// a single row. These collections are small (a handful per control plane); one generous page covers them.
const FETCH_CAP = 200;

interface MergedRow {
  key: string;
  name: string;
  repo?: Repo;
  source?: RepoSource;
}

// A remote URL (https://bitbucket.org/org/repo.git) is too long for the grid: it stretches the column and
// pushes everything else off-screen. The host alone (bitbucket.org) is enough to read at a glance; the full URL
// stays reachable through the tooltip and the copy button. Falls back to the raw string for values that don't
// parse as a URL (for example scp-style git remotes).
function remoteHost(url: string): string {
  try {
    return new URL(url).host;
  } catch {
    return url;
  }
}

function mergeByName(repos: Repo[], sources: RepoSource[]): MergedRow[] {
  const byName = new Map<string, MergedRow>();
  const row = (name: string): MergedRow => {
    const existing = byName.get(name);
    if (existing !== undefined) {
      return existing;
    }

    const created: MergedRow = { key: name, name };
    byName.set(name, created);
    return created;
  };

  for (const source of sources) {
    row(source.name).source = source;
  }

  for (const repo of repos) {
    row(repo.name).repo = repo;
  }

  return [...byName.values()].sort((a, b) => a.name.localeCompare(b.name));
}

/** The catalog's repos, each shown with its git source: register a source, watch it sync, and drill into a
 * synced repo's pipelines and lineage. */
export default function ReposPage() {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const openSyncTrace = useSyncTracePanel();
  const followSyncTrace = useFollowSyncTrace();
  const [registerOpen, setRegisterOpen] = useState(false);
  const [editSource, setEditSource] = useState<RepoSource | null>(null);
  const [attachRepo, setAttachRepo] = useState<Repo | null>(null);
  const [deleteRow, setDeleteRow] = useState<MergedRow | null>(null);
  const [credentialsOpen, setCredentialsOpen] = useState(false);
  const [confirmSync, setConfirmSync] = useState<RepoSource | null>(null);
  // Registering, editing and deleting a source is an admin's (it decides which remote the estate reads, with which
  // credential); syncing a registered one is an operator's. A viewer reads the list without those buttons.
  const { hasScope } = useAuth();
  const canOperate = hasScope("operate");
  const canAdmin = hasScope("admin");

  const reposQuery = useQuery({
    queryKey: ["repos", "list", FETCH_CAP],
    queryFn: () => repoApi.list({ page: 1, pageSize: FETCH_CAP }),
    refetchInterval: 8000,
  });
  const sourcesQuery = useQuery({
    queryKey: ["repo-sources", "list", FETCH_CAP],
    queryFn: () => repoSourceApi.list({ page: 1, pageSize: FETCH_CAP }),
    refetchInterval: (query) => repoSourcesRefetchInterval(query.state.data),
  });

  // Answered once the sync has happened (see RepoDetailPage), so the row's button spins for the sync's length.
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

  const rows = useMemo(
    () => mergeByName(reposQuery.data?.items ?? [], sourcesQuery.data?.items ?? []),
    [reposQuery.data, sourcesQuery.data],
  );

  const error = reposQuery.error ?? sourcesQuery.error;
  const loading = reposQuery.data === undefined || sourcesQuery.data === undefined;
  const truncated = (reposQuery.data?.total ?? 0) > FETCH_CAP || (sourcesQuery.data?.total ?? 0) > FETCH_CAP;

  const renderSync = (source: RepoSource | undefined) => {
    if (source === undefined) {
      return (
        <Tooltip>
          <TooltipTrigger asChild>
            <span>
              <Badge variant="outline">manual</Badge>
            </span>
          </TooltipTrigger>
          <TooltipContent>
            Synced outside the control plane (CLI db sync); no tracked git source.
          </TooltipContent>
        </Tooltip>
      );
    }

    // How it syncs in a word or two, and what that means for a merge on hover: an administrator sets whether a repository
    // syncs on its own or only on request, on the External triggers page.
    return (
      <RichTooltip title="How it syncs" body={syncModeDetail(source)}>
        <span data-testid="source-sync-mode">
          {source.enabled && !syncsOnRequest(source) ? (
            <Badge variant="outline" className="border-success/50 text-success">{syncModeText(source)}</Badge>
          ) : (
            <Badge variant="outline">{syncModeText(source)}</Badge>
          )}
        </span>
      </RichTooltip>
    );
  };

  const startSync = (source: RepoSource) => {
    syncNow.mutate(source.id);
    followSyncTrace(source.id, source.name);
  };

  const renderHealth = (source: RepoSource | undefined) => {
    if (source === undefined) {
      return <span className="text-muted-foreground">-</span>;
    }

    return source.lastError !== null ? (
      <Tooltip>
        <TooltipTrigger asChild>
          <button
            type="button"
            onClick={(e) => {
              e.stopPropagation();
              openSyncTrace(source.id, source.name);
            }}
            className="cursor-pointer"
            data-testid="source-error"
          >
            <Badge variant="destructive">error</Badge>
          </button>
        </TooltipTrigger>
        <TooltipContent className="max-w-lg break-words">
          {source.lastError}
          <span className="mt-1 block text-muted-foreground">Click to open the sync trace.</span>
        </TooltipContent>
      </Tooltip>
    ) : (
      <Badge variant="outline" className="border-success/50 text-success">ok</Badge>
    );
  };

  const columns: Column<MergedRow>[] = [
    {
      id: "name",
      header: "Name",
      render: (row) => (
        <span className="inline-flex items-center gap-2">
          <span className="font-medium">{row.name}</span>
          {row.source !== undefined && row.repo === undefined && (
            <Badge variant="outline" className="border-warning/50 text-warning">pending first sync</Badge>
          )}
          {row.source?.configuredBy && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Badge variant="outline" data-testid="source-configured">configured</Badge>
              </TooltipTrigger>
              <TooltipContent className="max-w-xs">
                Named in the control plane&apos;s configuration, <span className="font-mono">{row.source.configuredBy}</span>.
                Change it there; the control plane writes it when it next starts.
              </TooltipContent>
            </Tooltip>
          )}
        </span>
      ),
    },
    {
      id: "remoteUrl",
      header: "Remote URL",
      render: (row) => {
        const url = row.source?.remoteUrl ?? row.source?.localPath ?? row.repo?.remoteUrl;
        if (url === null || url === undefined || url === "") {
          return "-";
        }

        return (
          <span className="inline-flex items-center gap-1">
            <Tooltip delayDuration={400}>
              <TooltipTrigger asChild>
                <span className="cursor-default font-mono text-[12px] text-muted-foreground">
                  {remoteHost(url)}
                </span>
              </TooltipTrigger>
              <TooltipContent side="top" align="start" className="max-w-lg break-all">
                {url}
              </TooltipContent>
            </Tooltip>
            <CopyButton iconOnly label="Copy URL" text={url} testId="copy-remote-url" />
            {/* How the remote is read: its own reference, the host's GitHub App or token, or none. */}
            <GitCredentialGlyph credential={row.source?.credential} testId="source-credential" />
          </span>
        );
      },
    },
    { id: "branch", header: "Branch", render: (row) => row.source?.branch ?? "-" },
    { id: "sync", header: "Sync", render: (row) => renderSync(row.source) },
    {
      id: "lastSync",
      header: "Last sync",
      render: (row) => <RelativeTime value={row.source?.lastSyncUtc ?? row.repo?.lastSyncUtc ?? null} />,
    },
    { id: "sha", header: "Synced commit", render: (row) => <Mono>{row.source?.lastSyncedSha?.slice(0, 10) ?? "-"}</Mono> },
    { id: "health", header: "Health", render: (row) => renderHealth(row.source) },
    {
      id: "actions",
      header: "",
      align: "right",
      render: (row) => (
        <span className="inline-flex items-center justify-end gap-1">
          {/* Edit a git source in place, or (for a manual repo with no source) attach one so it becomes managed. A source
              the configuration names is changed there, so it offers neither an edit nor a delete. */}
          {canAdmin && !row.source?.configuredBy && (
          <Button
            variant="ghost"
            size="xs"
            onClick={(e) => {
              e.stopPropagation();
              if (row.source !== undefined) {
                setEditSource(row.source);
              } else if (row.repo !== undefined) {
                setAttachRepo(row.repo);
              }
            }}
            data-testid="source-edit"
          >
            <Pencil />
            Edit
          </Button>
          )}
          {canOperate && row.source !== undefined && (
            <Button
              variant="ghost"
              size="xs"
              disabled={!row.source.enabled || row.source.syncPending || (syncNow.isPending && syncNow.variables === row.source.id)}
              onClick={(e) => {
                e.stopPropagation();
                if (row.source !== undefined) {
                  // A repository that syncs only on request holds its commit on purpose: moving it to the tip is confirmed.
                  if (syncNowMoves(row.source)) {
                    setConfirmSync(row.source);
                  } else {
                    startSync(row.source);
                  }
                }
              }}
              data-testid="source-sync-now"
            >
              {row.source.syncPending || (syncNow.isPending && syncNow.variables === row.source.id)
                ? <Loader2 className="animate-spin" />
                : <RefreshCw />}
              {row.source.syncPending || (syncNow.isPending && syncNow.variables === row.source.id) ? "Syncing" : "Sync now"}
            </Button>
          )}
          {canAdmin && !row.source?.configuredBy && (
          <Button
            variant="ghost"
            size="xs"
            className="text-muted-foreground hover:text-destructive"
            onClick={(e) => {
              e.stopPropagation();
              setDeleteRow(row);
            }}
            data-testid="repo-delete-open"
          >
            <Trash2 />
            Delete
          </Button>
          )}
          {row.repo !== undefined && <ChevronRight className="size-4 text-muted-foreground" />}
        </span>
      ),
    },
  ];

  return (
    <Page data-testid="page-repos">
      <PageHeader
        title="Repos"
        actions={(
          <>
            <Button variant="outline" size="sm" onClick={() => setCredentialsOpen(true)} data-testid="open-git-credentials">
              <KeyRound />
              Git credentials
            </Button>
            {canAdmin && (
              <Button size="sm" onClick={() => setRegisterOpen(true)} data-testid="open-register-source">
                Register source
              </Button>
            )}
          </>
        )}
      />

      {error !== null && (
        isApiError(error)
          ? <CorrelationError error={error} />
          : <p className="text-[13px] text-destructive">{String(error)}</p>
      )}

      <DataTable
        columns={columns}
        rows={loading ? undefined : rows}
        rowKey={(row) => row.key}
        onRowClick={(row) => {
          if (row.repo !== undefined) {
            navigate(`/repos/${row.repo.id}`);
          }
        }}
        rowClickable={(row) => row.repo !== undefined}
        emptyMessage={canAdmin ? "No repos yet. Register a git source to sync one in." : "No repos yet. An admin registers a git source to sync one in."}
        skeletonRows={4}
        data-testid="repos-table"
      />

      {truncated && (
        <p className="text-xs text-muted-foreground">
          Showing the first {FETCH_CAP} repos and sources.
        </p>
      )}

      {credentialsOpen && <GitCredentialsSheet onClose={() => setCredentialsOpen(false)} />}
      {registerOpen && <RegisterSourceDialog onClose={() => setRegisterOpen(false)} />}
      {editSource !== null && (
        <RegisterSourceDialog source={editSource} onClose={() => setEditSource(null)} />
      )}
      {attachRepo !== null && (
        <RegisterSourceDialog presetName={attachRepo.name} onClose={() => setAttachRepo(null)} />
      )}
      {deleteRow !== null && (
        <RepoDeleteDialog
          name={deleteRow.name}
          repo={deleteRow.repo}
          source={deleteRow.source}
          onClose={() => setDeleteRow(null)}
        />
      )}
      <ConfirmDialog
        open={confirmSync !== null}
        title="Move to the tip of its branch"
        message={confirmSync === null ? "" : syncNowConfirmText(confirmSync)}
        confirmLabel="Sync now"
        onConfirm={() => {
          if (confirmSync !== null) {
            startSync(confirmSync);
          }

          setConfirmSync(null);
        }}
        onClose={() => setConfirmSync(null)}
      />
    </Page>
  );
}
