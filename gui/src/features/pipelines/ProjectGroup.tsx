import { useState } from "react";
import { ChevronDown, File, Folder, FolderOpen, Play } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from "@/components/ui/collapsible";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { TreeNode, TreeRoot, type TreeState } from "@/components/Tree";
import { cn } from "@/lib/utils";
import type { PipelineSummary, RepoTreeEntry } from "../../api/types";
import { useAuth } from "../../auth/AuthContext";
import { FlowKindBadge } from "../../components/FlowKindBadge";
import { ActiveBadge } from "../../components/StatusBadge";
import { formatBytes } from "../../lib/time";
import { flowKindIdentity, flowKindToneClasses } from "../../modules/flowKinds";
import { projectOf } from "../repos/project";
import { baseName, buildFolderTree, expandedFolders, opensFolder, type FolderNode } from "./folderTree";

/** Whether a pipeline matches a free-text search over the fields a user eyeballs to find a flow: its name, path,
 * kind (its value or the name its chip shows), and the project (folder) it groups under. `needle` must already be
 * lower-cased and trimmed. */
export function pipelineMatches(p: PipelineSummary, needle: string): boolean {
  return p.name.toLowerCase().includes(needle)
    || p.relativePath.toLowerCase().includes(needle)
    || p.kind.toLowerCase().includes(needle)
    || flowKindIdentity(p.kind).label.toLowerCase().includes(needle)
    || projectOf(p.relativePath).toLowerCase().includes(needle);
}

/** Group pipelines by their project (repo-root folder), each group's rows sorted by name and the groups sorted by
 * project name. */
export function groupByProject(pipelines: PipelineSummary[]): [string, PipelineSummary[]][] {
  const byProject = new Map<string, PipelineSummary[]>();
  for (const p of [...pipelines].sort((a, b) => a.name.localeCompare(b.name))) {
    const key = projectOf(p.relativePath);
    const group = byProject.get(key);
    if (group) {
      group.push(p);
    } else {
      byProject.set(key, [p]);
    }
  }
  return [...byProject.entries()].sort((a, b) => a[0].localeCompare(b[0]));
}

/**
 * One folder's rows: its sub-folders first, then the pipelines and the files sitting directly in it. Recursive, so a
 * repository laid out as `<project>/flows`, `<project>/data/<feed>/<well>` reads as the folders it actually has,
 * at whatever depth it has them, instead of one flat list where the structure survives only inside long path strings.
 */
function FolderRows({ node, onOpen, waveLabel }: {
  node: FolderNode;
  onOpen: (pipelineId: string) => void;
  waveLabel: (pipeline: PipelineSummary) => string | null;
}) {
  return (
    <>
      {node.folders.map((child) => (
        <TreeNode
          key={child.path}
          id={child.path}
          testId="repo-folder"
          label={<FolderLabel folder={child} />}
        >
          <FolderRows node={child} onOpen={onOpen} waveLabel={waveLabel} />
        </TreeNode>
      ))}
      {node.pipelines.map((p) => (
        <TreeNode key={p.id} id={p.id} testId="repo-pipeline" label={<PipelineLabel pipeline={p} wave={waveLabel(p)} />} />
      ))}
      {node.files.map((f) => (
        <TreeNode key={f.path} id={`file:${f.path}`} testId="repo-file" label={<FileLabel file={f} />} />
      ))}
    </>
  );
}

/** A folder row: its name, and what it holds counted through everything beneath it. */
function FolderLabel({ folder }: { folder: FolderNode }) {
  return (
    <>
      <span className="inline-flex shrink-0 text-muted-foreground">
        <Folder className="size-4" />
      </span>
      <span className="min-w-0 flex-1 truncate font-medium">{folder.name}</span>
      {folder.pipelineCount > 0 && (
        <Badge variant="outline" className="h-[18px] shrink-0 px-1.5 text-[11px]">
          {folder.pipelineCount} pipeline{folder.pipelineCount === 1 ? "" : "s"}
        </Badge>
      )}
      {folder.fileCount > 0 && (
        <Badge variant="outline" className="h-[18px] shrink-0 px-1.5 text-[11px] text-muted-foreground">
          {folder.fileCount} file{folder.fileCount === 1 ? "" : "s"}
        </Badge>
      )}
      {/* A folder the repository holds but nothing lives in says so, rather than reading as a broken listing. */}
      {folder.pipelineCount === 0 && folder.fileCount === 0 && (
        <Badge variant="outline" className="h-[18px] shrink-0 px-1.5 text-[11px] text-muted-foreground">empty</Badge>
      )}
    </>
  );
}

/** A flow's lineage wave, the label a row shows unless its view orders flows another way; none before lineage has
 * placed it. */
export function lineageWaveLabel(pipeline: PipelineSummary): string | null {
  return pipeline.wave === -1 ? null : `wave ${pipeline.wave}`;
}

/** A flow row: the name it runs under, its kind, its wave, and whether it is active. The folders above it already say
 * where its file is, so the path is not repeated here. The row's glyph is its kind's, in the kind's colour, so a folder
 * of flows reads by kind down its left edge. */
function PipelineLabel({ pipeline, wave }: { pipeline: PipelineSummary; wave: string | null }) {
  const identity = flowKindIdentity(pipeline.kind);
  const KindIcon = identity.icon;
  return (
    <>
      <span className="inline-flex shrink-0">
        <KindIcon aria-hidden className={cn("size-4", flowKindToneClasses(identity.tone).icon)} />
      </span>
      <span className="min-w-0 flex-1 truncate font-mono text-[12px] font-medium">{pipeline.name}</span>
      <FlowKindBadge kind={pipeline.kind} testId="repo-pipeline-kind" />
      {wave !== null && (
        <span className="shrink-0 text-[11px] tabular-nums text-muted-foreground" data-testid="repo-pipeline-wave">
          {wave}
        </span>
      )}
      <ActiveBadge active={pipeline.active} />
    </>
  );
}

/** A file row: its name and its size. Everything else about where it is, the folders above it already said. */
function FileLabel({ file }: { file: RepoTreeEntry }) {
  return (
    <>
      <span className="inline-flex shrink-0 text-muted-foreground">
        <File className="size-4" />
      </span>
      <span className="min-w-0 flex-1 truncate font-mono text-[12px] text-muted-foreground">{baseName(file.path)}</span>
      <span className="shrink-0 text-[11px] tabular-nums text-muted-foreground">{formatBytes(file.sizeBytes)}</span>
    </>
  );
}

/** One project (repo-root folder): a collapsible card whose body is the project's folder tree, so its flows and its
 * other files appear under the folders that hold them, with the workbench tree's own keyboard navigation. A project
 * that holds a batch flow (kind: batch) can be run as a unit, so "Run project" triggers that wave-ordered run.
 *
 * `defaultOpen` keys the collapsible so it remounts (and springs back open) when a search starts or clears, surfacing a
 * matching flow in a project the user had collapsed. */
export function ProjectGroup({
  project, rows, files = [], folders = [], repoId, filtered, defaultOpen = false, onOpen, onOpenFile, onRunBatch,
  waveLabel = lineageWaveLabel,
}: {
  project: string;
  rows: PipelineSummary[];
  /** The project's files that are NOT registered pipelines (SQL scripts, docs, excluded flows), from the repo's own
   * content listing. Empty where the caller has only the catalog (the pipelines page), which leaves the card with the
   * flows alone, still under the folders that hold them. */
  files?: RepoTreeEntry[];
  /** The project's folder paths as the repository lists them, so a folder holding nothing still shows in the tree. */
  folders?: string[];
  repoId: string;
  /** Whether the rows are what a search or a filter matched. The tree then holds only the folders on the way to them,
   * so they all start open and no match is left behind a collapsed folder. */
  filtered: boolean;
  /** Whether the tree starts expanded. Projects stay collapsed so a repo with dozens of them reads as a folder
   * outline the user opens one at a time; a search passes true so every matching project springs open. */
  defaultOpen?: boolean;
  /** Opens a flow, on a click or Enter on its row. */
  onOpen: (pipelineId: string) => void;
  /** Opens a file that is not a flow, on a click or Enter on its row; absent, a file's row only takes the selection. */
  onOpenFile?: (file: RepoTreeEntry) => void;
  onRunBatch: (repoId: string, flowName: string) => void;
  /** The wave a flow's row shows: its lineage wave, unless the view orders the flows another way (a schedule's fire). */
  waveLabel?: (pipeline: PipelineSummary) => string | null;
}) {
  // What the user has explicitly opened or closed, by folder path; every other folder is shut unless the rows are a
  // search's matches (opensFolder). Only the overrides are kept, never the whole expansion, so a folder that arrives
  // with a later query (the repository listing resolves after the catalog's flows) starts as the rest do without being
  // re-seeded.
  const [overrides, setOverrides] = useState<Record<string, boolean>>({});
  const [selectedId, setSelectedId] = useState<string | null>(null);
  // Running the project's batch takes the operate scope; a viewer browses the project without the button.
  const canOperate = useAuth().hasScope("operate");

  const inactive = rows.filter((r) => !r.active).length;
  // The project's batch flow (if any): the wave-ordered "run the whole project" entry point.
  const batch = rows.find((r) => r.kind === "batch" && r.active);
  const tree = buildFolderTree(project, rows, files, folders);
  const byId = new Map(rows.map((p) => [p.id, p]));
  const filesById = new Map(files.map((f) => [`file:${f.path}`, f]));

  const setOpen = (id: string, open: boolean) => setOverrides((current) => ({ ...current, [id]: open }));

  const treeState: TreeState = {
    expanded: expandedFolders(tree, overrides, filtered),
    setOpen,
    toggle: (id) => setOverrides((current) => ({ ...current, [id]: !opensFolder(current, id, filtered) })),
    selectedId,
    // Selecting a flow or a file opens it; selecting a folder only moves the selection, because its own click already
    // toggled it.
    select: (id) => {
      setSelectedId(id);
      const file = filesById.get(id);
      if (byId.has(id)) {
        onOpen(id);
      } else if (file !== undefined) {
        onOpenFile?.(file);
      }
    },
  };

  return (
    <Collapsible key={`${project}:${defaultOpen ? "open" : "shut"}`} defaultOpen={defaultOpen}>
      <Card className="gap-0 overflow-hidden rounded-lg p-0" data-testid="repo-project">
        {/* The trigger spans the row up to the action button, so a nested button never sits inside it. */}
        <div className="flex items-center gap-2 pr-2">
          <CollapsibleTrigger className="group flex min-w-0 flex-1 items-center gap-2 px-3 py-2 text-left hover:bg-accent/50">
            <ChevronDown className="size-4 shrink-0 text-muted-foreground transition-transform duration-120 group-data-[state=closed]:-rotate-90" />
            <FolderOpen className="size-4 shrink-0 text-muted-foreground" />
            <span className="truncate text-[13px] font-semibold">{project}</span>
            {/* A folder the sync imported nothing from still belongs in the outline; it says so rather than
                claiming "0 pipelines", which reads as a broken import. */}
            {rows.length === 0 ? (
              <Badge variant="outline" className="text-muted-foreground">no pipelines</Badge>
            ) : (
              <Badge variant="outline">{rows.length} pipeline{rows.length === 1 ? "" : "s"}</Badge>
            )}
            {files.length > 0 && (
              <Badge variant="outline" className="text-muted-foreground">
                {files.length} file{files.length === 1 ? "" : "s"}
              </Badge>
            )}
            {inactive > 0 && (
              <Badge variant="outline" className="border-warning/50 text-warning">
                {inactive} inactive
              </Badge>
            )}
          </CollapsibleTrigger>
          {canOperate && batch !== undefined && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  variant="outline"
                  size="xs"
                  className="shrink-0"
                  onClick={() => onRunBatch(repoId, batch.name)}
                  data-testid="run-project"
                >
                  <Play />
                  Run project
                </Button>
              </TooltipTrigger>
              <TooltipContent>
                {`Run this project's batch flow '${batch.name}' (members in wave order)`}
              </TooltipContent>
            </Tooltip>
          )}
        </div>
        <CollapsibleContent>
          <TreeRoot label={`${project} contents`} state={treeState} className="border-t py-1" testId="repo-project-tree">
            <FolderRows node={tree} onOpen={onOpen} waveLabel={waveLabel} />
          </TreeRoot>
        </CollapsibleContent>
      </Card>
    </Collapsible>
  );
}
