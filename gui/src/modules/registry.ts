// The GUI module contract: how a module built on top of this GUI adds pages, navigation, per-kind panels, search
// categories, dashboard tiles and branding without editing the pages it extends. A module build calls renderApp with its
// modules; SQLFlow's own entry registers none, so the product renders exactly as it ships. Registration happens once,
// before the first render, and every contribution is validated then, so a conflicting module fails at startup with a
// message that names it instead of rendering a half-wired page.

import type { ComponentType, ReactNode } from "react";
import type { LucideIcon } from "lucide-react";
import { setModuleRequestHeaders, setProblemRecoveries, type ProblemRecovery, type RequestCall } from "../api/client";
import type { PipelineDetail, RunDetail, RunSummary, RunValue, SearchCategory } from "../api/types";
import type { Column } from "../components/DataTable";
import type { MenuGroupLayout, MenuLayout, MenuSectionLayout } from "../layout/menuLayout";
import { extendNavigation } from "../layout/nav";
import { describeKind, registerCensus, type CensusSource } from "../lib/lsp/sqlflowLsp";
import { installModuleDesigns, type DesignContribution } from "../theme/designs";
import { installModuleBranding, type BrandingContribution } from "./branding";
import { checkHomePrompts } from "./homePrompts";
import type { RunMeasureOf } from "./runMeasure";

/**
 * Where a module's page renders: inside the workbench like every page, or in a window of its own, with nothing of the
 * workbench around it (no activity bar, side bar, tabs or status bar), for a view opened beside the workbench on a
 * second screen or as a pop-out.
 */
export type ModuleRouteFrame = "workbench" | "window";

/** A page a module adds, rendered signed-in before the catch-all route: in the workbench unless it asks for a window. */
export interface ModuleRoute {
  /** The router path, absolute (`/reports/:reportId`). */
  path: string;
  /** The page; pass a `lazyRoute(...)` component so the page's code loads with the page. */
  component: ComponentType;
  /** A scope the session must hold; without it the route redirects to the dashboard, like the admin pages. */
  requiredScope?: string;
  /**
   * Where the page renders; the workbench when absent. A window page holds the whole viewport and lays itself out in it,
   * and still needs a session: signed out, it goes to the login page like every other.
   */
  frame?: ModuleRouteFrame;
}

/** A navigation group a module adds to the activity bar, side bar and command palette. */
export interface ModuleNavGroup {
  id: string;
  label: string;
  icon: LucideIcon;
  requiresScope?: string;
  /** Anchored at the bottom of the activity bar, beside Settings. */
  bottom?: boolean;
  /** The id of the group this one follows; omitted, it goes after the last top group. */
  after?: string;
  /**
   * Labelled sections the group's entries are listed under, in the side bar and the command palette, in this order;
   * omitted, the entries are one list. Ids are unique within the group.
   */
  sections?: readonly ModuleNavSection[];
}

/** A labelled part of a module's navigation group. */
export interface ModuleNavSection {
  id: string;
  label: string;
}

/** A navigation entry a module adds to an existing group or to one of its own groups, or for a menu layout to place. */
export interface ModuleNavItem {
  /**
   * The id of the group the entry belongs to (`operate`, `workspace`, or a group a module adds). Omitted when a module
   * lays out the whole menu (`GuiModule.menu`), which places the entry, and so does its `section` and `after`.
   */
  group?: string;
  label: string;
  to: string;
  icon: LucideIcon;
  testId: string;
  /** What the page is for, in one or two plain sentences; "Explain this page" hands it to the assistant. */
  description: string;
  /** The `to` of the entry this one follows within its group; omitted, it is appended to the group. */
  after?: string;
  /** The id of a section its group declares; omitted, the entry is listed before the group's first section. */
  section?: string;
  /**
   * Paths below the root the entry owns besides its own: pages reached from it rather than from the menu, which light
   * the entry while they are shown and take its title unless a detail title names them. A path another entry has fails.
   */
  owns?: readonly string[];
}

/** The initial tab and title bar title of a detail route, before the page reports a richer one through useTabTitle. */
export interface ModuleDetailTitle {
  pattern: RegExp;
  title: (match: RegExpMatchArray) => string;
}

/**
 * The whole menu, laid out by a module: its groups in the order the activity bar and the side bar show them, the top ones
 * first, each with the paths of the entries listed straight under it and its sections with theirs. It lists every entry,
 * SQLFlow's and the modules', exactly once, and its groups are the only ones shown. It may name shortcuts, the entries
 * the activity bar opens in one click in place of an icon per group.
 */
export type ModuleMenu = MenuLayout<LucideIcon>;

/** A group of a module's menu layout. */
export type ModuleMenuGroup = MenuGroupLayout<LucideIcon>;

/** A labelled part of a group of a module's menu layout. */
export type ModuleMenuSection = MenuSectionLayout;

/** Everything one module adds to the navigation, as the navigation model receives it. */
export interface ModuleNavigation {
  moduleId: string;
  groups: readonly ModuleNavGroup[];
  items: readonly ModuleNavItem[];
  detailTitles: readonly ModuleDetailTitle[];
  menu?: ModuleMenu;
}

/** A tab a kind adds to the pipeline detail page, ahead of the built-in tabs. */
export interface PipelineTabContribution {
  /** The tab's value, which is also what `?tab=` names. */
  value: string;
  label: string;
  testId: string;
  render: (pipeline: PipelineDetail) => ReactNode;
}

/** A tab a kind adds to the run detail page, after the built-in tabs. */
export interface RunTabContribution {
  value: string;
  label: string;
  testId: string;
  render: (run: RunDetail) => ReactNode;
}

/** What a kind adds to the run detail page of its runs. */
export interface RunDetailContribution {
  /** Buttons beside Trace in the header. */
  headerActions?: (run: RunDetail) => ReactNode;
  /** Id chips after the built-in ones (run, repo, pipeline, group, commit). */
  headerMeta?: (run: RunDetail) => ReactNode;
  /** Detail pairs shown in place of the built-in row counts (rows loaded, inserted, updated, deleted). */
  headerDetails?: (run: RunDetail) => ReactNode;
  /** A card above the tabs: what the run was asked to do and what it reported. */
  card?: (run: RunDetail) => ReactNode;
  tabs?: readonly RunTabContribution[];
  /** Built-in tabs that say nothing about this kind's runs (`files`, `statements`, `surrogate-keys`, `assertions`, `health-metrics`). */
  hiddenTabs?: readonly string[];
}

/** The kind's part of a trigger request, as its fields report it. */
export interface TriggerBodyContribution {
  values?: Record<string, RunValue>;
  payload?: Record<string, unknown>;
  /** The first problem with what the fields hold, which keeps the dialog from submitting; null when they are valid. */
  error: string | null;
}

/** The props the trigger dialog gives a kind's fields. */
export interface TriggerFieldsProps {
  flowKind: string;
  /**
   * The pipeline the run is launched for, when the dialog knows it: the flow the launching context passed, or the one picked
   * and resolved from the repository's pipelines. Null while no single flow is resolved. Fields that offer choices the flow
   * itself declares read them through it, so an operator picks from what the flow allows instead of typing it.
   */
  pipelineId: string | null;
  /** The operation picked in the dialog, from the kinds the control plane registers; null when it offers none. */
  operation: string | null;
  /** The values of the run being repeated, or of the launching context; empty for a fresh launch. */
  initialValues: Readonly<Record<string, RunValue>>;
  /** The payload of the run being repeated, or of the launching context; null for a fresh launch. */
  initialPayload: Readonly<Record<string, unknown>> | null;
  /** Reports the kind's part of the request body whenever what the fields hold changes, and once when they mount. */
  onChange: (body: TriggerBodyContribution) => void;
}

/** What a kind adds to the trigger dialog: its fields, which also contribute their part of the request body. */
export interface TriggerContribution {
  Fields: ComponentType<TriggerFieldsProps>;
}

/**
 * The colour a flow kind wears, a slot of the validated chart palette (DESIGN.md 3.4) or the neutral text tone. SQLFlow's
 * own kinds take theirs by what they do with data: blue brings it in, violet loads and shapes tables, orange sends it
 * out, and neutral checks and orchestrates (DESIGN.md 3.5). Magenta is left for a module's kinds, which may take any of
 * the others too, so that the kinds one estate chains read apart. Green, yellow and red are not offered, because they
 * read as a status (DESIGN.md 3.2), and neither is aqua, which on the dark theme reads as green.
 */
export type FlowKindTone = "blue" | "violet" | "orange" | "magenta" | "neutral";

export const FLOW_KIND_TONES: readonly FlowKindTone[] = ["blue", "violet", "orange", "magenta", "neutral"];

/** How a flow kind is shown wherever a pipeline or run of it is. */
export interface FlowKindIdentity {
  /** The kind's name, short enough for a chip in a table row: "Ingestion", "Health check". */
  label: string;
  icon: LucideIcon;
  tone: FlowKindTone;
}

/** Everything a module adds for one flow kind (a `flowType` the control plane registers). */
export interface FlowKindContribution {
  kind: string;
  /**
   * How the kind is shown wherever a pipeline or run of it is: its name, icon and colour (flowKinds.ts describes
   * SQLFlow's own kinds the same way). Without it the kind is shown by its value with a neutral icon.
   */
  identity?: FlowKindIdentity;
  pipelineTabs?: readonly PipelineTabContribution[];
  /** The tab a pipeline of this kind opens on when the URL names none; the YAML tab otherwise. */
  defaultPipelineTab?: string;
  /** Built-in pipeline tabs that say nothing about this kind (`transforms`, `files`). */
  hiddenPipelineTabs?: readonly string[];
  /**
   * The order of the pipeline page's tabs, by value: the kind's own and the built-in ones it shows (`yaml`, `transforms`,
   * `runs`, `files`, `schedules`, `definition`), so a kind's tabs and the built-in ones can sit together by what they are
   * about. The tabs it names come first, in its order, and any it leaves out follow as they otherwise stand. Without it
   * the kind's own tabs lead and the built-in ones follow.
   */
  pipelineTabOrder?: readonly string[];
  /**
   * Built-in facts of the pipeline header that say nothing about this kind: `sourceServer`, `targetServer`, `batch`,
   * `wave`. The average file size needs no entry: it profiles the Files tab's history, so it goes with that tab.
   */
  hiddenPipelineFacts?: readonly string[];
  /** Detail pairs the kind adds to the pipeline header, after its source and target: where its flows deliver, say. */
  pipelineFacts?: (pipeline: PipelineDetail) => ReactNode;
  /** Extra columns on run lists of this kind: the pipeline's Runs tab, and the runs board filtered to the kind. */
  runColumns?: readonly Column<RunSummary>[];
  /**
   * The kind's own counts on run lists of this kind, in place of SQLFlow's row and file counts (Rows loaded, Inserted,
   * Updated, Deleted, Files), as `run.headerDetails` takes their place on a run's page: for a kind whose runs count
   * something other than rows. The lists then ask for the counts each run's result reports, which the columns read from
   * `RunSummary.resultCounts`. An empty list leaves the counts out.
   */
  runCountColumns?: readonly Column<RunSummary>[];
  /**
   * How much a run of this kind moved, read from the counts its result reports: for a kind whose runs count something
   * other than rows. The lineage graph's data view leads the kind's cards with it, charts it day by day and weighs the
   * lines out of its flows by it. Without it a run of the kind moved the rows it loaded.
   */
  runMeasure?: RunMeasureOf;
  run?: RunDetailContribution;
  trigger?: TriggerContribution;
}

/** A category a module adds to the combined search, read from the category of the same key in its result. */
export interface SearchCategoryContribution {
  key: string;
  render: (props: { query: string; category: SearchCategory<unknown> }) => ReactNode;
}

/** A tile a module adds to the dashboard's headline grid. */
export interface DashboardTileContribution {
  id: string;
  component: ComponentType;
}

/**
 * A section a module adds to the home page, under the headline counts: what its product is doing now, set in a
 * `HomeSection`. It renders inside the router and the signed-in session, so it may read the URL and call the API, and in
 * a suspense boundary of its own, so it may be a lazily loaded component.
 */
export interface HomeSectionContribution {
  /** Unique across modules; names the section in registration errors. */
  id: string;
  component: ComponentType;
}

/** What a module adds to the home page (DESIGN.md 12): questions to put to the assistant, and sections of its own. */
export interface HomeContribution {
  /**
   * Questions the home page offers to put to the assistant, each one click from the chat, in the order given: questions
   * about what the module adds, which its own tools answer. The home page shows the first few of every module's, and
   * SQLFlow's own when no module offers any (homePrompts.ts).
   */
  prompts?: readonly string[];
  sections?: readonly HomeSectionContribution[];
}

/**
 * A control a module adds to the workbench title bar, between the brand and the command palette: a context every page of
 * the module reads (the environment it works in, say), or a fact the whole workbench should see. It renders on the
 * title bar's ground, inside the router and the signed-in session, so it may read the URL and call the API; one that has
 * nothing to show renders nothing. Controls appear in registration order. The ground is the design's, light or dark
 * (DESIGN.md 3.3), so a control draws in the title bar's tokens (`text-title-bar-foreground` and its opacities,
 * `bg-title-bar-foreground/10` for a fill) and never in white.
 */
export interface TitleBarContribution {
  /** Unique across modules; names the control in registration errors. */
  id: string;
  component: ComponentType;
}

/**
 * A header a module adds to the authenticated calls the workbench makes to the control plane: a selection its title bar
 * control holds (the scope every one of its pages is read in, say), which the module's endpoints read. `value` is read as
 * each call is made, with the call's method and path, so a new selection reaches the next call and a header meant for
 * some routes is left off the others; null or blank leaves the header out of that call. A module cannot replace a header
 * SQLFlow sets itself (`Accept`, `Authorization`, `Content-Type`), and two modules cannot add the same one.
 */
export interface RequestHeaderContribution {
  /** The header's name, an HTTP token (letters, digits and `!#$%&'*+-.^_`|~`), unique across modules regardless of case. */
  name: string;
  value: (call: RequestCall) => string | null;
}

/**
 * How a module answers a call the control plane refused with a problem of the module's own (its `type`): the headers to
 * send the call once more with, such as a credential the problem asked for, or null to let the refusal stand. A rejection
 * is what the call rejects with instead. Each module's is asked in turn, and the first that answers wins.
 */
export type ProblemRecoveryContribution = ProblemRecovery;

/**
 * How a module asks the workbench's side bar to start. Each applies only to a person new to it in this browser, who has
 * never opened or closed the side bar, or never folded or unfolded its menu: once they have, their choice stands,
 * whatever a module asks.
 */
export interface SideBarContribution {
  /**
   * Starts the side bar closed on a first visit, with the activity bar beside it to open it, for a product whose pages
   * want the width more than the menu; absent or false, it starts open, as SQLFlow ships.
   */
  closedOnFirstVisit?: boolean;
  /**
   * Starts every group of the side bar's menu, and every section of a group, collapsed on a first visit, so the menu
   * opens as its headers and the person unfolds what they use; absent or false, it starts expanded, as SQLFlow ships.
   */
  menuCollapsedOnFirstVisit?: boolean;
}

/** The headers SQLFlow sets on its calls itself, which no module may replace. */
const RESERVED_HEADERS = new Set(["accept", "authorization", "content-type"]);

/** What an HTTP header name may be made of (RFC 9110 section 5.1, a token). */
const HEADER_NAME = /^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/;

/**
 * A key census file a module supplies for a flow kind it adds (`flowType`) or a document of its own (`documentType`), so
 * the YAML editor documents, colours and checks those documents as it does SQLFlow's own flows. The file is SQLFlow's
 * census format (`docs/reference/flow/keys*.json`) with the kind it describes at its top level. A product that does not
 * offer part of SQLFlow's own flows supplies one with `narrows`, whose top level is `narrow`, and the editor neither
 * offers nor documents what it names.
 */
export type CensusContribution = CensusSource;

/** A module: the unit a build registers. */
export interface GuiModule {
  /** Names the module in registration errors. */
  id: string;
  routes?: readonly ModuleRoute[];
  navGroups?: readonly ModuleNavGroup[];
  navItems?: readonly ModuleNavItem[];
  /**
   * The whole menu, for a product whose people work across SQLFlow's pages and its own: grouped by what they do there
   * rather than by who added a page. At most one registered module may lay it out, and it adds no groups of its own
   * (`navGroups`) and names no group on its entries. An entry it leaves out or lists twice, a path no entry has, and a
   * group or section that lists nothing are refused at registration, so a page SQLFlow adds later cannot drop out of
   * the menu unnoticed.
   */
  menu?: ModuleMenu;
  detailTitles?: readonly ModuleDetailTitle[];
  kinds?: readonly FlowKindContribution[];
  searchCategories?: readonly SearchCategoryContribution[];
  dashboardTiles?: readonly DashboardTileContribution[];
  /** The product's branding; at most one registered module may set it. */
  branding?: BrandingContribution;
  /**
   * Designs the module adds to the title bar's design menu, after SQLFlow's (DESIGN.md 3.7). At most one design, across
   * the modules, may start people in it.
   */
  designs?: readonly DesignContribution[];
  /** Key census files for the module's flow kinds and documents, which the YAML editor analyses them against. */
  census?: readonly CensusContribution[];
  /** Controls the module adds to the workbench title bar. */
  titleBar?: readonly TitleBarContribution[];
  /** Headers the module adds to every authenticated call to the control plane. */
  requestHeaders?: readonly RequestHeaderContribution[];
  /** How the module answers the control plane refusing a call with a problem of the module's own. */
  problemRecovery?: ProblemRecoveryContribution;
  /** How the workbench's side bar starts for a person new to it; at most one registered module may say. */
  sideBar?: SideBarContribution;
  /** What the module adds to the home page. */
  home?: HomeContribution;
}

interface Registered {
  routes: readonly ModuleRoute[];
  kinds: ReadonlyMap<string, FlowKindContribution>;
  searchCategories: readonly SearchCategoryContribution[];
  dashboardTiles: readonly DashboardTileContribution[];
  titleBar: readonly TitleBarContribution[];
  sideBarClosedOnFirstVisit: boolean;
  menuCollapsedOnFirstVisit: boolean;
  homePrompts: readonly string[];
  homeSections: readonly HomeSectionContribution[];
}

const NONE: Registered = {
  routes: [], kinds: new Map(), searchCategories: [], dashboardTiles: [], titleBar: [], sideBarClosedOnFirstVisit: false,
  menuCollapsedOnFirstVisit: false, homePrompts: [], homeSections: [],
};

let registered: Registered | null = null;

function claim(seen: Map<string, string>, key: string, moduleId: string, what: string): void {
  const owner = seen.get(key);
  if (owner !== undefined) {
    throw new Error(`GUI module '${moduleId}' adds ${what} '${key}', which module '${owner}' already adds.`);
  }

  seen.set(key, moduleId);
}

/**
 * Installs the modules of this build. Runs once, before the app renders: the navigation, routes and per-kind panels are
 * read while rendering, so a module registered later would never be seen.
 */
export function registerModules(modules: readonly GuiModule[]): void {
  if (registered !== null) {
    throw new Error("GUI modules are already registered; registerModules runs once, before the app renders.");
  }

  const moduleIds = new Set<string>();
  const routePaths = new Map<string, string>();
  const kindOwners = new Map<string, string>();
  const categoryOwners = new Map<string, string>();
  const tileOwners = new Map<string, string>();
  const censusOwners = new Map<string, string>();
  const titleBarOwners = new Map<string, string>();
  const headerOwners = new Map<string, string>();
  const requestHeaders: RequestHeaderContribution[] = [];
  const problemRecoveries: ProblemRecoveryContribution[] = [];
  const routes: ModuleRoute[] = [];
  const kinds = new Map<string, FlowKindContribution>();
  const searchCategories: SearchCategoryContribution[] = [];
  const dashboardTiles: DashboardTileContribution[] = [];
  const titleBar: TitleBarContribution[] = [];
  const homeSectionOwners = new Map<string, string>();
  const homePrompts: string[] = [];
  const homeSections: HomeSectionContribution[] = [];
  let sideBarOwner: string | null = null;
  let sideBarClosedOnFirstVisit = false;
  let menuCollapsedOnFirstVisit = false;

  for (const module of modules) {
    if (module.id.trim() === "") {
      throw new Error("A GUI module needs a non-blank id.");
    }

    if (moduleIds.has(module.id)) {
      throw new Error(`The GUI module '${module.id}' is registered twice.`);
    }

    moduleIds.add(module.id);

    for (const route of module.routes ?? []) {
      if (!route.path.startsWith("/")) {
        throw new Error(`GUI module '${module.id}' adds the route '${route.path}', which is not an absolute path.`);
      }

      claim(routePaths, route.path, module.id, "the route");
      routes.push(route);
    }

    for (const kind of module.kinds ?? []) {
      claim(kindOwners, kind.kind, module.id, "the flow kind");
      if (kind.identity !== undefined) {
        if (kind.identity.label.trim() === "") {
          throw new Error(`GUI module '${module.id}' names the flow kind '${kind.kind}' with a blank label.`);
        }

        if (!FLOW_KIND_TONES.includes(kind.identity.tone)) {
          throw new Error(
            `GUI module '${module.id}' gives the flow kind '${kind.kind}' the tone '${String(kind.identity.tone)}'; `
            + `the tones are ${FLOW_KIND_TONES.join(", ")}.`,
          );
        }
      }

      const tabValues = new Set<string>();
      for (const tab of kind.pipelineTabs ?? []) {
        if (tabValues.has(tab.value)) {
          throw new Error(`GUI module '${module.id}' adds the pipeline tab '${tab.value}' to kind '${kind.kind}' twice.`);
        }

        tabValues.add(tab.value);
      }

      kinds.set(kind.kind, kind);
    }

    for (const category of module.searchCategories ?? []) {
      claim(categoryOwners, category.key, module.id, "the search category");
      searchCategories.push(category);
    }

    for (const tile of module.dashboardTiles ?? []) {
      claim(tileOwners, tile.id, module.id, "the dashboard tile");
      dashboardTiles.push(tile);
    }

    for (const control of module.titleBar ?? []) {
      if (control.id.trim() === "") {
        throw new Error(`GUI module '${module.id}' adds a title bar control with a blank id.`);
      }

      claim(titleBarOwners, control.id, module.id, "the title bar control");
      titleBar.push(control);
    }

    for (const header of module.requestHeaders ?? []) {
      if (!HEADER_NAME.test(header.name)) {
        throw new Error(`GUI module '${module.id}' adds the request header '${header.name}', which is not an HTTP header name.`);
      }

      if (RESERVED_HEADERS.has(header.name.toLowerCase())) {
        throw new Error(`GUI module '${module.id}' adds the request header '${header.name}', which SQLFlow sets on every call itself.`);
      }

      claim(headerOwners, header.name.toLowerCase(), module.id, "the request header");
      requestHeaders.push(header);
    }

    if (module.problemRecovery !== undefined) {
      problemRecoveries.push(module.problemRecovery);
    }

    if (module.sideBar !== undefined
      && (module.sideBar.closedOnFirstVisit !== undefined || module.sideBar.menuCollapsedOnFirstVisit !== undefined)) {
      if (sideBarOwner !== null) {
        throw new Error(
          `GUI module '${module.id}' says how the side bar starts on a first visit, which module '${sideBarOwner}' already says.`,
        );
      }

      sideBarOwner = module.id;
      sideBarClosedOnFirstVisit = module.sideBar.closedOnFirstVisit ?? false;
      menuCollapsedOnFirstVisit = module.sideBar.menuCollapsedOnFirstVisit ?? false;
    }

    homePrompts.push(...checkHomePrompts(module.id, module.home?.prompts ?? []));

    for (const section of module.home?.sections ?? []) {
      if (section.id.trim() === "") {
        throw new Error(`GUI module '${module.id}' adds a home page section with a blank id.`);
      }

      claim(homeSectionOwners, section.id, module.id, "the home page section");
      homeSections.push(section);
    }

    for (const census of module.census ?? []) {
      claim(censusOwners, describeKind(census), module.id, "the key census for");
      registerCensus(census);
    }
  }

  extendNavigation(modules.map((module) => ({
    moduleId: module.id,
    groups: module.navGroups ?? [],
    items: module.navItems ?? [],
    detailTitles: module.detailTitles ?? [],
    menu: module.menu,
  })));
  installModuleBranding(modules.flatMap((module) => (
    module.branding === undefined ? [] : [{ moduleId: module.id, branding: module.branding }]
  )));
  installModuleDesigns(modules.map((module) => ({ moduleId: module.id, designs: module.designs ?? [] })));

  setModuleRequestHeaders(requestHeaders);
  setProblemRecoveries(problemRecoveries);
  registered = {
    routes, kinds, searchCategories, dashboardTiles, titleBar, sideBarClosedOnFirstVisit, menuCollapsedOnFirstVisit,
    homePrompts, homeSections,
  };
}

/** The pages the registered modules add in one frame: the workbench (the default) or a window of their own. */
export function moduleRoutes(frame: ModuleRouteFrame = "workbench"): readonly ModuleRoute[] {
  return (registered ?? NONE).routes.filter((route) => (route.frame ?? "workbench") === frame);
}

/** What a registered module adds for this flow kind, if any. */
export function kindContribution(kind: string | null | undefined): FlowKindContribution | undefined {
  return kind === null || kind === undefined ? undefined : (registered ?? NONE).kinds.get(kind);
}

/** The flow kinds the registered modules contribute to, in registration order. */
export function contributedKinds(): readonly string[] {
  return [...(registered ?? NONE).kinds.keys()];
}

/** The search categories the registered modules add, in registration order. */
export function moduleSearchCategories(): readonly SearchCategoryContribution[] {
  return (registered ?? NONE).searchCategories;
}

/** The dashboard tiles the registered modules add, in registration order. */
export function moduleDashboardTiles(): readonly DashboardTileContribution[] {
  return (registered ?? NONE).dashboardTiles;
}

/** The questions the registered modules offer the assistant on the home page, in registration order. */
export function moduleHomePrompts(): readonly string[] {
  return (registered ?? NONE).homePrompts;
}

/** The sections the registered modules add to the home page, in registration order. */
export function moduleHomeSections(): readonly HomeSectionContribution[] {
  return (registered ?? NONE).homeSections;
}

/** The title bar controls the registered modules add, in registration order. */
export function moduleTitleBarItems(): readonly TitleBarContribution[] {
  return (registered ?? NONE).titleBar;
}

/**
 * Whether the workbench's side bar starts closed for a person who has never opened or closed it in this browser: true
 * only when a registered module asks for it, so SQLFlow's own build starts it open.
 */
export function sideBarClosedOnFirstVisit(): boolean {
  return (registered ?? NONE).sideBarClosedOnFirstVisit;
}

/**
 * Whether every group and section of the side bar's menu starts collapsed in a browser that keeps none of them yet: true
 * only when a registered module asks for it, so SQLFlow's own build starts the menu expanded.
 */
export function menuCollapsedOnFirstVisit(): boolean {
  return (registered ?? NONE).menuCollapsedOnFirstVisit;
}
