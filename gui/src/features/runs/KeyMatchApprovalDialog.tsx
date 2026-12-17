import { useState } from "react";
import { Link } from "react-router-dom";
import { useMutation, useQuery } from "@tanstack/react-query";
import { CircleAlert, Loader2, ShieldCheck } from "lucide-react";
import { toast } from "sonner";
import { Alert, AlertDescription } from "@/components/ui/alert";
import {
  AlertDialog, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Skeleton } from "@/components/ui/skeleton";
import { isApiError } from "../../api/client";
import { runApi } from "../../api/endpoints";
import type { KeyMatchApprovalAccepted, KeyMatchApprovalPlan } from "../../api/types";
import { approvalFirstStep, followerBounds, withheldCount, withheldReason } from "./keyMatch";

function failure(error: unknown): string {
  return isApiError(error) ? error.detail ?? error.title : String(error);
}

/** One step of what the approval runs, in the order it runs them. */
function Step({ index, title, effect, testId }: { index: number; title: string; effect: string; testId: string }) {
  return (
    <li className="flex gap-2.5 rounded-md border px-3 py-2" data-testid={testId}>
      <span className="mt-px flex size-4.5 shrink-0 items-center justify-center rounded-full bg-muted text-[11px] font-medium text-muted-foreground">
        {index}
      </span>
      <span className="flex min-w-0 flex-col gap-0.5">
        <span className="text-[13px] font-medium leading-tight">{title}</span>
        <span className="text-[12px] leading-snug text-muted-foreground">{effect}</span>
      </span>
    </li>
  );
}

/**
 * Approving the rows an ingestion flow's key match withheld (sqlflow/docs/reference/flow/ing-match-keys-threshold.md, Approving
 * a withheld key match): what was held and why, then exactly what approving runs, in order: the flow again, its key match letting
 * through at most the rows shown, and the flows a module runs after it (a flow that reads the marks and acts on them), each
 * with the most it lets through. A word such a flow asks for (where it acts) is typed back. Opened from the run's page and from
 * a module's page that shows the held rows, so it reads the same wherever the person meets it.
 */
export function KeyMatchApprovalDialog({ runId, open, onClose, onApproved }: {
  /** The run whose key match withheld the rows. */
  runId: string;
  open: boolean;
  onClose: () => void;
  onApproved: (accepted: KeyMatchApprovalAccepted, plan: KeyMatchApprovalPlan) => void;
}) {
  const [typed, setTyped] = useState("");
  const [wasOpen, setWasOpen] = useState(open);
  if (open !== wasOpen) {
    setWasOpen(open);
    if (open) {
      setTyped("");
    }
  }

  const plan = useQuery({
    queryKey: ["runs", runId, "key-match-approval"],
    queryFn: () => runApi.keyMatchApproval(runId),
    enabled: open,
    staleTime: 0,
  });
  const approve = useMutation({
    mutationFn: (shown: KeyMatchApprovalPlan) =>
      runApi.approveKeyMatch(runId, { expected: shown.rows, followers: followerBounds(shown), confirm: shown.confirm ? typed.trim() : null }),
    onSuccess: (accepted, shown) => {
      onApproved(accepted, shown);
      onClose();
    },
    onError: (error) => toast.error(failure(error)),
  });

  const busy = approve.isPending;
  const shown = plan.data;
  const confirmWord = shown?.confirm ?? null;
  const confirmed = confirmWord === null || typed.trim().toLowerCase() === confirmWord.toLowerCase();
  const first = shown ? approvalFirstStep(shown) : null;

  return (
    <AlertDialog open={open} onOpenChange={(next) => !next && !busy && onClose()}>
      <AlertDialogContent data-testid="key-match-approval-dialog" className="max-h-[calc(100dvh-2rem)] max-w-lg gap-4 overflow-y-auto">
        <AlertDialogHeader className="gap-1 text-left">
          <div className="flex items-center gap-2">
            <AlertDialogTitle className="flex min-w-0 flex-1 items-center gap-2">
              <ShieldCheck className="size-4 shrink-0 text-warning" />
              {shown?.marked === true ? "Approve the rows the key match marked" : "Approve the rows the key match held"}
            </AlertDialogTitle>
            {confirmWord !== null && <Badge variant="secondary" className="font-mono" data-testid="key-match-approval-confirm-word">{confirmWord}</Badge>}
          </div>
          <AlertDialogDescription className="break-words" data-testid="key-match-approval-subject">
            {shown
              ? `${shown.flowName}: the source no longer holds ${withheldCount(shown.rows, shown.weighed)} of ${shown.target}.`
              : "Reading what the key match held."}
          </AlertDialogDescription>
        </AlertDialogHeader>

        {plan.isPending && <Skeleton className="h-32 w-full rounded-md" />}
        {plan.isError && (
          <Alert variant="destructive" data-testid="key-match-approval-error">
            <CircleAlert />
            <AlertDescription>{failure(plan.error)}</AlertDescription>
          </Alert>
        )}

        {/* Why it held, for a key match that did: one that acted (a later run's, say) held nothing to explain. */}
        {shown && shown.reason !== "" && (
          <p className="text-[12.5px] leading-snug" data-testid="key-match-approval-why">
            {`${withheldReason({ withheld: shown.reason === "empty-source" ? "empty-source" : "threshold", thresholdPercent: shown.thresholdPercent, thresholdRows: shown.thresholdRows ?? null, thresholdFromRun: shown.thresholdFromRun, candidateRows: shown.rows })} Approve only when the source really lost them.`}
          </p>
        )}

        {shown?.marked === true && (
          <p className="text-[12.5px] leading-snug" data-testid="key-match-approval-marked">
            {`${shown.flowName}'s key match already marked these rows deleted, and what follows it has not read them since: approving runs only that, letting exactly these rows through. Approve only when the source really lost them.`}
          </p>
        )}

        {shown?.laterRunId && (
          <p className="text-[12px] leading-snug text-muted-foreground" data-testid="key-match-approval-later">
            {`These are the counts of ${shown.flowName}'s latest key match, run `}
            <Link to={`/runs/${shown.laterRunId}`} onClick={onClose} className="font-mono text-primary hover:underline">
              {shown.laterRunId.slice(0, 8)}
            </Link>
            {", which came after the run this was opened from."}
          </p>
        )}

        {shown && !shown.approvable && (
          <Alert data-testid="key-match-approval-refusal">
            <CircleAlert />
            <AlertDescription>{shown.refusal}</AlertDescription>
          </Alert>
        )}

        {shown?.approvable && (first !== null || shown.followers.length > 0) && (
          <>
            <ol className="flex flex-col gap-1.5" data-testid="key-match-approval-steps">
              {first !== null && <Step index={1} title={first.title} effect={first.effect} testId="key-match-approval-step-flow" />}
              {shown.followers.map((follower, index) => (
                <Step
                  key={follower.flowName}
                  index={index + (first === null ? 1 : 2)}
                  title={`${first === null && index === 0 ? "Run" : "Then"} ${follower.flowName}`}
                  effect={follower.does}
                  testId={`key-match-approval-step-${follower.flowName}`}
                />
              ))}
            </ol>
            {confirmWord !== null && (
              <div className="flex flex-col gap-1.5">
                <Label htmlFor="key-match-approval-confirm" className="text-[12px] font-normal text-muted-foreground">
                  <span>
                    {"Type "}
                    <span className="font-mono font-medium text-foreground">{confirmWord}</span>
                    {" to confirm."}
                  </span>
                </Label>
                <Input
                  id="key-match-approval-confirm"
                  value={typed}
                  onChange={(event) => setTyped(event.target.value)}
                  disabled={busy}
                  autoComplete="off"
                  spellCheck={false}
                  className="h-8 font-mono"
                  data-testid="key-match-approval-confirm-input"
                />
              </div>
            )}
          </>
        )}

        <AlertDialogFooter>
          <Button variant="ghost" size="sm" onClick={onClose} disabled={busy} data-testid="key-match-approval-cancel">
            {shown?.approvable ? "Cancel" : "Close"}
          </Button>
          {shown?.approvable && (
            <Button
              variant="destructive"
              size="sm"
              onClick={() => approve.mutate(shown)}
              disabled={busy || !confirmed}
              data-testid="key-match-approval-confirm"
            >
              {busy ? <Loader2 className="animate-spin" /> : <ShieldCheck />}
              {`Approve ${shown.rows.toLocaleString("en-US")} row${shown.rows === 1 ? "" : "s"}`}
            </Button>
          )}
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  );
}
