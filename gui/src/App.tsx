import { Suspense } from "react";
import { Navigate, Route, Routes, useLocation } from "react-router-dom";
import LoginPage from "./auth/LoginPage";
import { TopProgressBar } from "./components/TopProgressBar";
import { RequireAuth, RequireScope, ScopedContent } from "./auth/RequireAuth";
import AppShell from "./layout/AppShell";
import WindowFrame from "./layout/WindowFrame";
import { lazyRoute } from "./lib/lazyRoute";
import { moduleRoutes, type ModuleRouteFrame } from "./modules/registry";

// Feature pages are lazy so heavy dependencies (Monaco, React Flow, Recharts) load with their page, not at boot.
const DashboardPage = lazyRoute("DashboardPage", () => import("./features/dashboard/DashboardPage"));
const DeviceApprovalPage = lazyRoute("DeviceApprovalPage", () => import("./auth/DeviceApprovalPage"));
const ChatPage = lazyRoute("ChatPage", () => import("./features/chat/ChatPage"));
const QueryResultPage = lazyRoute("QueryResultPage", () => import("./features/chat/QueryResultPage"));
const InsightsPage = lazyRoute("InsightsPage", () => import("./features/insights/InsightsPage"));
const DataStreamsPage = lazyRoute("DataStreamsPage", () => import("./features/datastreams/DataStreamsPage"));
const RunsPage = lazyRoute("RunsPage", () => import("./features/runs/RunsPage"));
const RunDetailPage = lazyRoute("RunDetailPage", () => import("./features/runs/RunDetailPage"));
const RunGroupPage = lazyRoute("RunGroupPage", () => import("./features/runs/RunGroupPage"));
const NodesPage = lazyRoute("NodesPage", () => import("./features/nodes/NodesPage"));
const ReposPage = lazyRoute("ReposPage", () => import("./features/repos/ReposPage"));
const RepoDetailPage = lazyRoute("RepoDetailPage", () => import("./features/repos/RepoDetailPage"));
const PipelinesPage = lazyRoute("PipelinesPage", () => import("./features/pipelines/PipelinesPage"));
const PipelineDetailPage = lazyRoute("PipelineDetailPage", () => import("./features/pipelines/PipelineDetailPage"));
const SchedulesPage = lazyRoute("SchedulesPage", () => import("./features/schedules/SchedulesPage"));
const ScheduleTimelinePage = lazyRoute("ScheduleTimelinePage", () => import("./features/schedules/ScheduleTimelinePage"));
const DatasourcesPage = lazyRoute("DatasourcesPage", () => import("./features/datasources/DatasourcesPage"));
const IntegrationsPage = lazyRoute("IntegrationsPage", () => import("./features/integrations/IntegrationsPage"));
const DatasourceBrowsePage = lazyRoute("DatasourceBrowsePage", () => import("./features/datasources/DatasourceBrowsePage"));
const DiscoverPage = lazyRoute("DiscoverPage", () => import("./features/discover/DiscoverPage"));
const UniqueKeyDetectionPage = lazyRoute("UniqueKeyDetectionPage", () => import("./features/datasources/UniqueKeyDetectionPage"));
const CatalogPage = lazyRoute("CatalogPage", () => import("./features/catalog/CatalogPage"));
const SchemaChangesPage = lazyRoute("SchemaChangesPage", () => import("./features/catalog/SchemaChangesPage"));
const ReportsPage = lazyRoute("ReportsPage", () => import("./features/reports/ReportsPage"));
const ReportPage = lazyRoute("ReportPage", () => import("./features/reports/ReportPage"));
const LineagePage = lazyRoute("LineagePage", () => import("./features/lineage/LineagePage"));
const SubscribersPage = lazyRoute("SubscribersPage", () => import("./features/subscribers/SubscribersPage"));
const LineageGraphPage = lazyRoute("LineageGraphPage", () => import("./features/lineage/LineageGraphPage"));
const SearchPage = lazyRoute("SearchPage", () => import("./features/search/SearchPage"));
const UsersPage = lazyRoute("UsersPage", () => import("./features/users/UsersPage"));
const AccessAuditPage = lazyRoute("AccessAuditPage", () => import("./features/access-audit/AccessAuditPage"));
const SemanticLayerPage = lazyRoute("SemanticLayerPage", () => import("./features/semantic-layer/SemanticLayerPage"));
const ExternalTriggersPage = lazyRoute("ExternalTriggersPage", () => import("./features/external-triggers/ExternalTriggersPage"));
const AccessTokensPage = lazyRoute("AccessTokensPage", () => import("./features/tokens/AccessTokensPage"));
const NotificationsPage = lazyRoute("NotificationsPage", () => import("./features/notifications/NotificationsPage"));
const MaintenancePage = lazyRoute("MaintenancePage", () => import("./features/maintenance/MaintenancePage"));

/** The graph moved from /lineage/graph to /lineage; forward old links, preserving the repo/view query string. */
function LineageGraphRedirect() {
  const { search } = useLocation();
  return <Navigate to={`/lineage${search}`} replace />;
}

/** The routes of the pages the registered modules add in one frame, each behind the scope it asks for. */
function moduleRouteElements(frame: ModuleRouteFrame) {
  return moduleRoutes(frame).map(({ path, component: ModulePage, requiredScope }) => (
    <Route
      key={path}
      path={path}
      element={requiredScope === undefined
        ? <ModulePage />
        : (
          <RequireScope scope={requiredScope}>
            <ModulePage />
          </RequireScope>
        )}
    />
  ));
}

/**
 * The pages shown in the workbench, as routes: SQLFlow's own and the ones the registered modules add, each behind what it
 * asks of the session. A frame other than the workbench's (embed/HostedApp.tsx) lists the same routes inside its own, so
 * a page added here is a page there.
 */
export function workbenchPages() {
  return (
    <>
      <Route path="/" element={<DashboardPage />} />
      {/* The SQLFlow assistant: chat over the estate, tools served by the SQLFlow MCP server. */}
      <Route path="/chat" element={<ChatPage />} />
      {/* One finished query drawn as a chart: where an answer given outside the GUI links to. */}
      <Route path="/query-results/:taskId" element={<QueryResultPage />} />
      <Route path="/insights" element={<InsightsPage />} />
      {/* Which tables have stopped receiving data, from the run history's own write statistics. */}
      <Route path="/datastreams" element={<DataStreamsPage />} />
      <Route path="/runs" element={<RunsPage />} />
      <Route path="/runs/groups/:groupId" element={<RunGroupPage />} />
      <Route path="/runs/:runId" element={<RunDetailPage />} />
      <Route path="/nodes" element={<NodesPage />} />
      <Route path="/repos" element={<ReposPage />} />
      <Route path="/repos/:repoId" element={<RepoDetailPage />} />
      <Route path="/pipelines" element={<PipelinesPage />} />
      <Route path="/pipelines/:pipelineId" element={<PipelineDetailPage />} />
      {/* Timeline route sits above the table route so the sidebar's Timeline entry resolves; both live under
          /schedules so the Schedules nav group stays highlighted. */}
      <Route path="/schedules/timeline" element={<ScheduleTimelinePage />} />
      <Route path="/schedules" element={<SchedulesPage />} />
      <Route path="/datasources" element={<DatasourcesPage />} />
      <Route path="/integrations" element={<IntegrationsPage />} />
      {/* The Integrations page briefly shipped as "REST APIs"; keep the old path working for bookmarks. */}
      <Route path="/rest-apis" element={<Navigate to="/integrations" replace />} />
      {/* The tools whose every use runs on a node take the operate scope: a viewer is told so in place of the page. */}
      <Route
        path="/datasources/browse"
        element={(
          <ScopedContent scope="operate" what="Browsing a datasource live" testId="datasource-browse-no-scope">
            <DatasourceBrowsePage />
          </ScopedContent>
        )}
      />
      <Route
        path="/discover"
        element={(
          <ScopedContent scope="operate" what="Discovering a source" testId="discover-no-scope">
            <DiscoverPage />
          </ScopedContent>
        )}
      />
      {/* Top-level path (not under /datasources) so the sidebar's startsWith selection stays unambiguous. */}
      <Route
        path="/key-detection"
        element={(
          <ScopedContent scope="operate" what="Detecting a key" testId="key-detection-no-scope">
            <UniqueKeyDetectionPage />
          </ScopedContent>
        )}
      />
      {/* Repo sources merged into the Repos page; keep the old path working for bookmarks. */}
      <Route path="/repo-sources" element={<Navigate to="/repos" replace />} />
      {/* The explorer tree over every catalog object and flow, with per-node details. */}
      <Route path="/catalog" element={<CatalogPage />} />
      {/* The graph is the lineage landing; the searchable object catalog is the secondary explorer. */}
      <Route path="/lineage" element={<LineageGraphPage />} />
      <Route path="/lineage/objects" element={<LineagePage />} />
      {/* The consumption side: who reads the warehouse, and through which queries. */}
      <Route path="/reports" element={<ReportsPage />} />
      <Route path="/reports/:reportId" element={<ReportPage />} />
      <Route path="/schema-changes" element={<SchemaChangesPage />} />
      <Route path="/subscribers" element={<SubscribersPage />} />
      {/* The graph used to live here; keep the old link working, carrying any repo/view query through. */}
      <Route path="/lineage/graph" element={<LineageGraphRedirect />} />
      <Route path="/search" element={<SearchPage />} />
      {/* Self-service and available to any authenticated user; no scope guard beyond RequireAuth. */}
      <Route path="/settings/tokens" element={<AccessTokensPage />} />
      <Route path="/settings/notifications" element={<NotificationsPage />} />
      <Route path="/settings/maintenance" element={<MaintenancePage />} />
      <Route
        path="/users"
        element={(
          <RequireScope scope="admin">
            <UsersPage />
          </RequireScope>
        )}
      />
      <Route
        path="/access-audit"
        element={(
          <RequireScope scope="admin">
            <AccessAuditPage />
          </RequireScope>
        )}
      />
      <Route
        path="/semantic-layer"
        element={(
          <RequireScope scope="admin">
            <SemanticLayerPage />
          </RequireScope>
        )}
      />
      <Route
        path="/external-triggers"
        element={(
          <RequireScope scope="admin">
            <ExternalTriggersPage />
          </RequireScope>
        )}
      />
      {/* Saved answers moved into the AI context page as its example queries; keep old links working. */}
      <Route path="/saved-answers" element={<Navigate to="/semantic-layer?tab=examples" replace />} />
      {/* The column policy page became the AI context page; keep old links working. */}
      <Route path="/column-policies" element={<Navigate to="/semantic-layer" replace />} />
      {/* The pages this build's GUI modules add (none in SQLFlow's own build), inside the workbench like every page. */}
      {moduleRouteElements("workbench")}
      <Route path="*" element={<Navigate to="/" replace />} />
    </>
  );
}

/** The pages shown in a window of their own, with nothing of the workbench around them, as routes. */
export function windowPages() {
  return (
    <>
      <Route path="/device" element={<DeviceApprovalPage />} />
      {moduleRouteElements("window")}
    </>
  );
}

export default function App() {
  return (
    <Suspense fallback={<TopProgressBar />}>
      <Routes>
        <Route path="/login" element={<LoginPage />} />
        {/* The pages a module opens in a window of their own: signed in, with nothing of the workbench around them. */}
        <Route
          element={(
            <RequireAuth>
              <WindowFrame />
            </RequireAuth>
          )}
        >
          {windowPages()}
        </Route>
        <Route
          element={(
            <RequireAuth>
              <AppShell />
            </RequireAuth>
          )}
        >
          {workbenchPages()}
        </Route>
      </Routes>
    </Suspense>
  );
}
