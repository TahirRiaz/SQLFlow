//! The loader's own word on an open document.
//!
//! The engine checks a document against the key census as it is typed: its shape, its keys and the values a key may
//! take. Whether the document runs is decided by the loader of the host that runs it, with the modules that host
//! carries: it reads every value and the rules between them, and refuses a document with a sentence that names the
//! node it refuses. The client names a program that answers for that loader (`initializationOptions.checker`, such as
//! a command line's `validate --stdio`). It runs as one long-lived process, warm after its first answer, reading one
//! request per line on its standard input and answering each with one line on its standard output:
//!
//! ```json
//! {"id":1,"path":"C:/estate/flows/orders.flow.yaml","text":"name: Orders\n..."}
//! {"id":1,"problems":[{"severity":"error","message":"'export.size' must be at least 1, got 0."}]}
//! ```
//!
//! Each problem is placed on the node it names ([`place`]) and held there, by its path, while the document is edited,
//! beside the engine's own findings ([`merge`]), until the next answer replaces it. A checker that cannot be started,
//! stops, or does not answer in time is started again, at most [`STARTS_ALLOWED`] times in [`STARTS_WINDOW`]; past
//! that it is left stopped, and the editor keeps the engine's findings alone.

use std::collections::VecDeque;
use std::fmt;
use std::path::PathBuf;
use std::process::Stdio;
use std::sync::{Arc, Mutex as StdMutex};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use sqlflow_lang::document::Step;
use sqlflow_lang::features::{Diagnostic, Severity};
use sqlflow_lang::placement;
use sqlflow_lang::{FlowDocument, Position};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader, Lines};
use tokio::process::{Child, ChildStdin, ChildStdout, Command};
use tokio::task::JoinHandle;

/// How many times the checker is started within [`STARTS_WINDOW`] before it is left stopped.
pub const STARTS_ALLOWED: usize = 3;
/// The window [`STARTS_ALLOWED`] counts starts in.
pub const STARTS_WINDOW: Duration = Duration::from_secs(300);
/// How long the first answer of a started checker may take: it builds its host and compiles its code first.
pub const FIRST_ANSWER_WAIT: Duration = Duration::from_secs(60);
/// How long any later answer may take.
pub const ANSWER_WAIT: Duration = Duration::from_secs(20);
/// The largest document sent to the checker. A larger one is left to the engine's own checks.
pub const LARGEST_DOCUMENT: usize = 8 * 1024 * 1024;
/// The code the editor shows on a finding of the loader's.
pub const LOADER_CODE: &str = "flow-loader";

/// How many lines of the checker's standard error are kept, to say why it stopped.
const STDERR_LINES_KEPT: usize = 20;
/// How many lines that are not an answer the checker may write before an answer, before it is taken for broken.
const NOISE_LINES_ALLOWED: usize = 200;

/// The program that answers for the loader, as the client named it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CheckerCommand {
    pub program: PathBuf,
    pub args: Vec<String>,
    /// The folder it runs in: the workspace's, so a path it resolves from there resolves as a terminal's would.
    pub cwd: Option<PathBuf>,
}

impl fmt::Display for CheckerCommand {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.program.display())?;
        for arg in &self.args {
            write!(f, " {arg}")?;
        }
        Ok(())
    }
}

/// The checker an `initializationOptions` value names in `checker`: `{ "command": "<program>", "args": ["..."] }`.
/// Ok(None) when it names none; Err with what is wrong when it names one that cannot be used.
pub fn command_from(options: Option<&Value>, cwd: Option<PathBuf>) -> Result<Option<CheckerCommand>, String> {
    let Some(checker) = options.and_then(|o| o.get("checker")).filter(|c| !c.is_null()) else {
        return Ok(None);
    };
    let program = checker
        .get("command")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|c| !c.is_empty())
        .ok_or_else(|| format!("initializationOptions.checker names no command: {checker}"))?;
    let args = match checker.get("args") {
        None | Some(Value::Null) => Vec::new(),
        Some(Value::Array(items)) => items
            .iter()
            .map(|a| a.as_str().map(str::to_string).ok_or_else(|| format!("initializationOptions.checker.args holds {a}, which is not text")))
            .collect::<Result<_, _>>()?,
        Some(other) => return Err(format!("initializationOptions.checker.args is {other}, which is not a list")),
    };
    Ok(Some(CheckerCommand { program: PathBuf::from(program), args, cwd }))
}

/// What the loader says about a document, as the checker answers it: a sentence, and the place in the document when
/// the loader knows one (a line and a column from 1).
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct Problem {
    pub severity: String,
    pub message: String,
    #[serde(default)]
    pub line: Option<u32>,
    #[serde(default)]
    pub column: Option<u32>,
}

/// A problem held at its place in the document.
#[derive(Debug, Clone, PartialEq)]
pub struct Finding {
    pub severity: Severity,
    pub message: String,
    pub place: Place,
}

/// Where a finding is shown.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Place {
    /// On the node at this path, wherever its lines move to.
    Node(Vec<Step>),
    /// On the document as a whole (its `flowType` or `documentType` key, else its first key): the loader named no node
    /// the document holds.
    Document,
}

/// Places a problem in the document it was found in: at the node under the position the loader gives, else at the node
/// its sentence names, else on the document.
pub fn place(doc: &FlowDocument, problem: &Problem) -> Finding {
    let at_position = problem.line.filter(|&line| line >= 1).and_then(|line| {
        let character = problem.column.unwrap_or(1).saturating_sub(1);
        placement::path_at(doc, Position { line: line - 1, character })
    });
    let place = at_position
        .or_else(|| placement::path_in_message(doc, &problem.message))
        .map_or(Place::Document, Place::Node);
    let severity = match problem.severity.trim().to_ascii_lowercase().as_str() {
        "warning" => Severity::Warning,
        "information" | "info" => Severity::Information,
        "hint" => Severity::Hint,
        // An error, and any word this server does not know: a refusal is shown as one rather than played down.
        _ => Severity::Error,
    };
    Finding { severity, message: problem.message.clone(), place }
}

/// How grave a severity is, the gravest highest.
fn gravity(severity: Severity) -> u8 {
    match severity {
        Severity::Error => 3,
        Severity::Warning => 2,
        Severity::Information => 1,
        Severity::Hint => 0,
    }
}

/// The engine's findings and the loader's, as the editor shows them. While the document does not parse, only the
/// engine's: its syntax error is the one to fix, and the loader's findings come back once it parses. A finding on a node
/// the document no longer holds is left out until the loader is asked again. Where the engine already says something
/// about the node the loader refuses (a misspelt key, a value of the wrong kind), the engine's words are kept, since they
/// say what to write instead, at the loader's severity when that is graver: the loader is the one that refuses.
pub fn merge(doc: &FlowDocument, mut diagnostics: Vec<Diagnostic>, findings: &[Finding]) -> Vec<Diagnostic> {
    if !doc.is_complete() {
        return diagnostics;
    }
    for finding in findings {
        let (range, on_node) = match &finding.place {
            Place::Node(steps) => match placement::range_of(doc, steps) {
                Some(range) => (range, true),
                None => continue,
            },
            Place::Document => (doc.document_range(), false),
        };
        if on_node {
            let engine = diagnostics
                .iter_mut()
                .find(|d| d.range.start.line == range.start.line && gravity(d.severity) >= gravity(Severity::Warning));
            if let Some(engine) = engine {
                if gravity(finding.severity) > gravity(engine.severity) {
                    engine.severity = finding.severity;
                }
                continue;
            }
        }
        diagnostics.push(Diagnostic {
            range,
            severity: finding.severity,
            message: finding.message.clone(),
            code: Some(LOADER_CODE.to_string()),
        });
    }
    diagnostics
}

/// Why a check gave no answer.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CheckFailure {
    /// The program could not be started.
    Start(String),
    /// The program stopped, with its exit and the last of what it wrote to its standard error.
    Exited(String),
    /// The program did not answer within the time allowed.
    TimedOut(Duration),
    /// The program answered with something that is not an answer to the request.
    Protocol(String),
    /// The program answered that it could not check the document, and why.
    Refused(String),
    /// The program stopped too often and is left stopped.
    GivenUp(String),
}

impl fmt::Display for CheckFailure {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CheckFailure::Start(why) => write!(f, "could not be started: {why}"),
            CheckFailure::Exited(why) => write!(f, "stopped: {why}"),
            CheckFailure::TimedOut(wait) => write!(f, "gave no answer within {} seconds and was stopped", wait.as_secs()),
            CheckFailure::Protocol(why) => write!(f, "answered something that is not an answer: {why}"),
            CheckFailure::Refused(why) => write!(f, "could not check the document: {why}"),
            CheckFailure::GivenUp(why) => write!(f, "is left stopped: {why}"),
        }
    }
}

#[derive(Serialize)]
struct Request<'a> {
    id: u64,
    path: &'a str,
    text: &'a str,
}

#[derive(Deserialize)]
struct Answer {
    id: u64,
    #[serde(default)]
    problems: Vec<Problem>,
    #[serde(default)]
    error: Option<String>,
}

/// A started checker and the pipes to it.
struct Running {
    child: Child,
    stdin: ChildStdin,
    stdout: Lines<BufReader<ChildStdout>>,
    stderr: Arc<StdMutex<VecDeque<String>>>,
    stderr_reader: JoinHandle<()>,
    next_id: u64,
    answered: bool,
}

/// The checker process: started when first needed, kept while it answers, started again when it stops.
pub struct Checker {
    command: CheckerCommand,
    running: Option<Running>,
    starts: VecDeque<Instant>,
    last_failure: Option<CheckFailure>,
    given_up: Option<String>,
    first_answer_wait: Duration,
    answer_wait: Duration,
}

impl Checker {
    pub fn new(command: CheckerCommand) -> Self {
        Self::with_waits(command, FIRST_ANSWER_WAIT, ANSWER_WAIT)
    }

    /// A checker that waits as long as given for its first answer and for each later one.
    pub fn with_waits(command: CheckerCommand, first_answer_wait: Duration, answer_wait: Duration) -> Self {
        Checker {
            command,
            running: None,
            starts: VecDeque::new(),
            last_failure: None,
            given_up: None,
            first_answer_wait,
            answer_wait,
        }
    }

    pub fn command(&self) -> &CheckerCommand {
        &self.command
    }

    /// Starts the checker when it is not running, so its first answer comes sooner. Answers the process id when this
    /// call started it.
    pub fn start(&mut self) -> Result<Option<u32>, CheckFailure> {
        if let Some(why) = &self.given_up {
            return Err(CheckFailure::GivenUp(why.clone()));
        }
        if self.running.is_some() {
            return Ok(None);
        }

        let now = Instant::now();
        while self.starts.front().is_some_and(|&at| now.duration_since(at) > STARTS_WINDOW) {
            self.starts.pop_front();
        }
        if self.starts.len() >= STARTS_ALLOWED {
            let last = self.last_failure.as_ref().map_or_else(|| "no reason was given".to_string(), ToString::to_string);
            let why = format!(
                "{} was started {} times within {} minutes; the last time it {last}",
                self.command,
                self.starts.len(),
                STARTS_WINDOW.as_secs() / 60
            );
            self.given_up = Some(why.clone());
            return Err(CheckFailure::GivenUp(why));
        }
        self.starts.push_back(now);

        let mut command = Command::new(&self.command.program);
        command
            .args(&self.command.args)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .kill_on_drop(true);
        if let Some(cwd) = &self.command.cwd {
            command.current_dir(cwd);
        }
        #[cfg(windows)]
        {
            // CREATE_NO_WINDOW: the checker is a console program, and the editor's server has no console of its own, so
            // without this a window would open for it.
            command.creation_flags(0x0800_0000);
        }

        let mut child = command.spawn().map_err(|e| self.failed(CheckFailure::Start(format!("{}: {e}", self.command))))?;
        let pid = child.id();
        let (Some(stdin), Some(stdout), Some(stderr)) = (child.stdin.take(), child.stdout.take(), child.stderr.take()) else {
            // Each was asked for as a pipe above, so a child is always given all three.
            return Err(self.failed(CheckFailure::Start(format!("{}: its standard streams were not opened", self.command))));
        };

        let kept = Arc::new(StdMutex::new(VecDeque::with_capacity(STDERR_LINES_KEPT)));
        let sink = Arc::clone(&kept);
        let stderr_reader = tokio::spawn(async move {
            let mut lines = BufReader::new(stderr).lines();
            while let Ok(Some(line)) = lines.next_line().await {
                tracing::debug!(target: "checker", "{line}");
                if let Ok(mut kept) = sink.lock() {
                    if kept.len() == STDERR_LINES_KEPT {
                        kept.pop_front();
                    }
                    kept.push_back(line);
                }
            }
        });

        self.running = Some(Running {
            child,
            stdin,
            stdout: BufReader::new(stdout).lines(),
            stderr: kept,
            stderr_reader,
            next_id: 1,
            answered: false,
        });
        Ok(pid)
    }

    /// What the loader says about the document at `path` holding `text`.
    pub async fn check(&mut self, path: &str, text: &str) -> Result<Vec<Problem>, CheckFailure> {
        self.start()?;
        let Some(running) = self.running.as_mut() else {
            // start() leaves a running checker or answers why not.
            return Err(CheckFailure::Start(format!("{} did not start", self.command)));
        };

        let id = running.next_id;
        running.next_id += 1;
        let request = serde_json::to_string(&Request { id, path, text })
            .map_err(|e| CheckFailure::Protocol(format!("the request could not be written: {e}")))?;
        let wait = if running.answered { self.answer_wait } else { self.first_answer_wait };

        let outcome = match tokio::time::timeout(wait, exchange(running, id, request)).await {
            Err(_) => Err(CheckFailure::TimedOut(wait)),
            Ok(outcome) => outcome,
        };
        match outcome {
            Ok(answer) => {
                running.answered = true;
                match answer.error {
                    Some(why) => Err(self.failed(CheckFailure::Refused(why))),
                    None => Ok(answer.problems),
                }
            }
            Err(failure) => {
                let failure = self.stop(failure).await;
                Err(self.failed(failure))
            }
        }
    }

    /// Records why the checker failed, for the reason given when it is left stopped.
    fn failed(&mut self, failure: CheckFailure) -> CheckFailure {
        self.last_failure = Some(failure.clone());
        failure
    }

    /// Stops the running checker, and adds to an exit what it wrote to its standard error before it stopped.
    async fn stop(&mut self, failure: CheckFailure) -> CheckFailure {
        let Some(mut running) = self.running.take() else {
            return failure;
        };
        if let Err(e) = running.child.start_kill() {
            tracing::debug!(target: "checker", "the checker had already stopped: {e}");
        }
        let status = match tokio::time::timeout(Duration::from_secs(5), running.child.wait()).await {
            Ok(Ok(status)) => status.to_string(),
            Ok(Err(e)) => format!("its exit could not be read: {e}"),
            Err(_) => "it did not stop within 5 seconds of being told to".to_string(),
        };
        // The standard error is read to its end once the process is gone; what it wrote last says why it stopped.
        if tokio::time::timeout(Duration::from_secs(2), &mut running.stderr_reader).await.is_err() {
            running.stderr_reader.abort();
        }
        let said = running.stderr.lock().map(|kept| kept.iter().cloned().collect::<Vec<_>>().join(" | ")).unwrap_or_default();
        match failure {
            CheckFailure::Exited(_) => {
                let said = if said.is_empty() { String::new() } else { format!("; it wrote: {}", clip(&said, 800)) };
                CheckFailure::Exited(format!("{status}{said}"))
            }
            other => other,
        }
    }
}

/// Sends one request and reads lines until its answer: a line that is not an answer (a host that writes to its standard
/// output when it starts, say) is passed over, up to [`NOISE_LINES_ALLOWED`] of them.
async fn exchange(running: &mut Running, id: u64, request: String) -> Result<Answer, CheckFailure> {
    let sent = async {
        running.stdin.write_all(request.as_bytes()).await?;
        running.stdin.write_all(b"\n").await?;
        running.stdin.flush().await
    };
    sent.await.map_err(|e| CheckFailure::Exited(format!("it stopped reading requests ({e})")))?;

    let mut noise = 0;
    loop {
        match running.stdout.next_line().await {
            Ok(Some(line)) => match serde_json::from_str::<Answer>(&line) {
                Ok(answer) if answer.id == id => return Ok(answer),
                Ok(answer) => {
                    return Err(CheckFailure::Protocol(format!("it answered request {} when request {id} was waiting", answer.id)));
                }
                Err(_) => {
                    noise += 1;
                    tracing::debug!(target: "checker", "not an answer: {}", clip(&line, 200));
                    if noise > NOISE_LINES_ALLOWED {
                        return Err(CheckFailure::Protocol(format!("it wrote {noise} lines that are not answers, the last: {}", clip(&line, 200))));
                    }
                }
            },
            Ok(None) => return Err(CheckFailure::Exited(String::new())),
            Err(e) => return Err(CheckFailure::Protocol(format!("its answer could not be read: {e}"))),
        }
    }
}

/// The text cut to at most `limit` characters.
fn clip(text: &str, limit: usize) -> String {
    if text.chars().count() <= limit {
        text.to_string()
    } else {
        format!("{}...", text.chars().take(limit).collect::<String>())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use sqlflow_lang::features;
    use std::io::{BufRead, Write};

    /// A module's own document, whose nodes take `$` settings.
    const DOCUMENT: &str = "documentType: summary
name: Orders
version: 1.0.0
rows:
  data:
    Total:
      $from: amount
      $whenMissing: hold
    Count:
      $from: lines
";

    const REFUSAL: &str = "rows.data.Total is marked $whenMissing, and the document names no fallback";

    fn problem(message: &str) -> Problem {
        Problem { severity: "error".into(), message: message.into(), line: None, column: None }
    }

    #[test]
    fn a_checker_is_named_by_a_command_and_its_arguments() {
        let options = serde_json::json!({ "checker": { "command": " sqlflow ", "args": ["validate", "--stdio"] } });
        let command = command_from(Some(&options), Some(PathBuf::from("C:/estate"))).expect("usable").expect("named");
        assert_eq!(command.program, PathBuf::from("sqlflow"));
        assert_eq!(command.args, vec!["validate", "--stdio"]);
        assert_eq!(command.to_string(), "sqlflow validate --stdio");

        assert_eq!(command_from(None, None), Ok(None));
        assert_eq!(command_from(Some(&serde_json::json!({ "checker": null })), None), Ok(None));
        assert!(command_from(Some(&serde_json::json!({ "checker": { "command": "" } })), None).unwrap_err().contains("no command"));
        assert!(command_from(Some(&serde_json::json!({ "checker": { "command": "x", "args": [1] } })), None).unwrap_err().contains("not text"));
        assert!(command_from(Some(&serde_json::json!({ "checker": { "command": "x", "args": "y" } })), None).unwrap_err().contains("not a list"));
    }

    #[test]
    fn a_problem_is_placed_on_the_node_its_position_or_its_sentence_names() {
        let doc = FlowDocument::parse(DOCUMENT);
        let named = place(&doc, &problem(REFUSAL));
        assert_eq!(named.severity, Severity::Error);
        assert_eq!(
            named.place,
            Place::Node(vec![Step::Key("rows".into()), Step::Key("data".into()), Step::Key("Total".into()), Step::Key("$whenMissing".into())])
        );

        let positioned = Problem { line: Some(10), column: Some(13), ..problem("invalid YAML - Property 'x' not found") };
        assert_eq!(place(&doc, &positioned).place, Place::Node(vec![Step::Key("rows".into()), Step::Key("data".into()), Step::Key("Count".into()), Step::Key("$from".into())]));

        let nowhere = Problem { severity: "warning".into(), ..problem("the flow's connection embeds a credential") };
        let finding = place(&doc, &nowhere);
        assert_eq!(finding.place, Place::Document);
        assert_eq!(finding.severity, Severity::Warning);
    }

    #[test]
    fn a_finding_follows_its_node_when_lines_are_added_above_it() {
        let found_in = FlowDocument::parse(DOCUMENT);
        let finding = place(&found_in, &problem(REFUSAL));
        let edited = FlowDocument::parse(&DOCUMENT.replace("version: 1.0.0\n", "version: 1.0.0\ndescription: x\n\n"));
        let shown = merge(&edited, Vec::new(), std::slice::from_ref(&finding));
        assert_eq!(shown.len(), 1);
        assert_eq!(shown[0].range.start.line, 9, "two lines lower, still on $whenMissing");
        assert_eq!(shown[0].code.as_deref(), Some(LOADER_CODE));

        // Once the node is gone the finding is not shown on another line.
        let removed = FlowDocument::parse(&DOCUMENT.replace("      $whenMissing: hold\n", ""));
        assert!(merge(&removed, Vec::new(), &[finding]).is_empty());
    }

    #[test]
    fn the_engines_word_on_the_same_node_is_kept_at_the_loaders_severity() {
        let src = "name: demo\nsource:\n  type: csv\nload:\n  batchSize: lots\n";
        let doc = FlowDocument::parse(src);
        let engine = features::diagnostics(&doc);
        let typed = engine.iter().find(|d| d.code.as_deref() == Some("flow-invalid-type")).expect("the engine flags it");
        assert_eq!(typed.severity, Severity::Error);
        let loader = place(&doc, &Problem { line: Some(5), column: Some(14), ..problem("invalid YAML at line 5, column 14 - the input string 'lots' was not in a correct format") });
        let shown = merge(&doc, engine.clone(), &[loader]);
        assert_eq!(shown.len(), engine.len(), "no second mark on the same value");

        // A warning of the engine's that the loader refuses outright is shown as the error it is.
        let batch_size = doc.locations.iter().find(|l| l.steps.last() == Some(&Step::Key("batchSize".into()))).and_then(|l| l.key_range).expect("indexed");
        let warned = vec![Diagnostic { range: batch_size, severity: Severity::Warning, message: "w".into(), code: None }];
        let refused = place(&doc, &problem("load.batchSize must be at least 1"));
        let shown = merge(&doc, warned, &[refused]);
        assert_eq!(shown.len(), 1);
        assert_eq!(shown[0].severity, Severity::Error);
        assert_eq!(shown[0].message, "w");
    }

    #[test]
    fn a_document_that_does_not_parse_shows_its_syntax_error_and_not_the_loaders_findings() {
        let broken = FlowDocument::parse("name: demo\n  bad: : :\n");
        let finding = Finding { severity: Severity::Error, message: "from before".into(), place: Place::Document };
        let shown = merge(&broken, features::diagnostics(&broken), &[finding]);
        assert!(shown.iter().all(|d| d.code.as_deref() != Some(LOADER_CODE)), "{shown:?}");
    }

    #[test]
    fn a_finding_about_the_whole_document_is_shown_beside_the_engines_word_on_that_line() {
        let doc = FlowDocument::parse("flowType: notAKind\nname: x\n");
        let engine = features::diagnostics(&doc);
        assert!(engine.iter().any(|d| d.range.start.line == 0));
        let whole = Finding { severity: Severity::Error, message: "the file it names beside it is not in the repository".into(), place: Place::Document };
        let shown = merge(&doc, engine.clone(), &[whole]);
        assert_eq!(shown.len(), engine.len() + 1);
        assert_eq!(shown.last().map(|d| d.range.start.line), Some(0));
    }

    // --- The process -----------------------------------------------------------------------------------------------

    /// The argument that makes this test program a checker of its own (see `fake_checker`). The test runner reads it as
    /// one more name to run, which no test has, so it changes nothing else.
    const FAKE: &str = "sqlflow-lsp-fake-checker";

    /// A checker for the tests below, which run this test program again as one. It answers each request by what the
    /// document says: `STOP` exits at once after writing a reason to its standard error, `SLOW` takes ten seconds,
    /// `NOISE` writes lines that are not answers first, `REFUSE` answers an error, and every line `ERR: <text>` is a
    /// problem. Run without the argument, as every test run does, it is an empty test that passes. The runner's own
    /// lines on standard output ("running 1 test") reach the checker's reader too, which passes over them as it must.
    #[test]
    fn fake_checker() {
        if !std::env::args().any(|arg| arg == FAKE) {
            return;
        }
        let stdin = std::io::stdin();
        let mut stdout = std::io::stdout().lock();
        // The runner has written "test checks::tests::fake_checker ... " with no line end; the answers start on a line
        // of their own.
        writeln!(stdout).ok();
        for line in stdin.lock().lines() {
            let Ok(line) = line else { break };
            let request: Value = serde_json::from_str(&line).expect("a request is JSON");
            let id = request["id"].as_u64().expect("a request has an id");
            let text = request["text"].as_str().unwrap_or_default();
            if text.contains("STOP") {
                eprintln!("fatal: the host could not be built");
                std::process::exit(3);
            }
            if text.contains("SLOW") {
                std::thread::sleep(Duration::from_secs(10));
            }
            if text.contains("NOISE") {
                writeln!(stdout, "Starting the host...").ok();
                writeln!(stdout, "{{\"not\": \"an answer\"}}").ok();
            }
            let answer = if text.contains("REFUSE") {
                serde_json::json!({ "id": id, "error": "the request names no path" })
            } else {
                let problems: Vec<Value> = text
                    .lines()
                    .filter_map(|l| l.strip_prefix("ERR: "))
                    .map(|m| serde_json::json!({ "severity": "error", "message": m, "path": request["path"] }))
                    .collect();
                serde_json::json!({ "id": id, "problems": problems })
            };
            writeln!(stdout, "{answer}").ok();
            stdout.flush().ok();
        }
    }

    fn fake(first_answer_wait: Duration, answer_wait: Duration) -> Checker {
        let program = std::env::current_exe().expect("the test program");
        Checker::with_waits(
            CheckerCommand {
                program,
                args: vec![
                    "--exact".into(),
                    "checks::tests::fake_checker".into(),
                    FAKE.into(),
                    "--nocapture".into(),
                    "--test-threads=1".into(),
                ],
                cwd: None,
            },
            first_answer_wait,
            answer_wait,
        )
    }

    #[tokio::test]
    async fn a_checker_answers_each_document_and_stays_running_between_them() {
        let mut checker = fake(Duration::from_secs(30), Duration::from_secs(30));
        let first = checker.check("C:/a.yaml", "name: x\nERR: source.type is wrong\nERR: target is missing\n").await.expect("answers");
        assert_eq!(first.iter().map(|p| p.message.as_str()).collect::<Vec<_>>(), vec!["source.type is wrong", "target is missing"]);
        let second = checker.check("C:/a.yaml", "name: x\n").await.expect("answers again");
        assert!(second.is_empty());
        let noisy = checker.check("C:/a.yaml", "NOISE\nERR: once\n").await.expect("passes over lines that are not answers");
        assert_eq!(noisy.len(), 1);
        assert_eq!(checker.starts.len(), 1, "one process for every answer");
        assert_eq!(checker.check("C:/a.yaml", "REFUSE").await, Err(CheckFailure::Refused("the request names no path".into())));
    }

    #[tokio::test]
    async fn a_checker_that_stops_says_why_and_is_started_again_until_it_is_given_up() {
        let mut checker = fake(Duration::from_secs(30), Duration::from_secs(30));
        let Err(CheckFailure::Exited(why)) = checker.check("C:/a.yaml", "STOP").await else {
            panic!("a stopped checker is an exit");
        };
        assert!(why.contains("the host could not be built"), "{why}");
        assert_eq!(checker.check("C:/a.yaml", "ERR: back\n").await.expect("started again").len(), 1);
        assert!(checker.check("C:/a.yaml", "STOP").await.is_err());
        assert!(checker.check("C:/a.yaml", "name: x\n").await.is_ok(), "the third start");
        assert!(checker.check("C:/a.yaml", "STOP").await.is_err());
        let given_up = checker.check("C:/a.yaml", "name: x\n").await;
        assert!(
            matches!(given_up, Err(CheckFailure::GivenUp(ref why)) if why.contains("started 3 times") && why.contains("could not be built")),
            "{given_up:?}"
        );
        assert!(checker.given_up.is_some());
    }

    #[tokio::test]
    async fn a_checker_that_does_not_answer_in_time_is_stopped() {
        let mut checker = fake(Duration::from_secs(30), Duration::from_millis(500));
        checker.check("C:/a.yaml", "name: x\n").await.expect("the first answer");
        let started = Instant::now();
        assert_eq!(checker.check("C:/a.yaml", "SLOW").await, Err(CheckFailure::TimedOut(Duration::from_millis(500))));
        assert!(started.elapsed() < Duration::from_secs(8), "it is not waited for");
        assert!(checker.running.is_none());
        assert!(checker.check("C:/a.yaml", "ERR: again\n").await.is_ok(), "a new one answers");
    }

    #[tokio::test]
    async fn a_program_that_cannot_be_started_says_so() {
        let mut checker = Checker::new(CheckerCommand { program: PathBuf::from("C:/no/such/sqlflow-checker.exe"), args: vec![], cwd: None });
        let Err(CheckFailure::Start(why)) = checker.check("C:/a.yaml", "x").await else {
            panic!("a missing program cannot be started");
        };
        assert!(why.contains("sqlflow-checker"), "{why}");
    }
}
