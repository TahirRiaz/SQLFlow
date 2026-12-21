//! SQLFlow `.flow.yaml` analysis engine.
//!
//! This crate is protocol-free: it parses a flow document and answers editor
//! questions (completion, hover, diagnostics, symbols, code actions) against
//! SQLFlow's embedded key census. The language server (`sqlflow-lsp`) wraps it
//! in LSP; the MCP server (`sqlflow-mcp`) reuses [`features::diagnostics`] for
//! its `validate_flow` tool. Keeping the engine free of `tower-lsp`/`rmcp` lets
//! both consume it, mirroring the DeltaForge protocol/analysis/parser split.

pub mod census;
pub mod context;
pub mod document;
pub mod features;
pub mod placement;
pub mod text;
pub mod yaml;

pub use document::FlowDocument;
pub use text::{LineIndex, Position, Range};

/// Analyse a document and return its diagnostics in one call (used by the MCP
/// `validate_flow` tool and by tests).
pub fn analyze(source: &str) -> Vec<features::Diagnostic> {
    let doc = FlowDocument::parse(source);
    features::diagnostics(&doc)
}

/// The version the servers surface on startup (the language server's `serverInfo`). A product built on SQLFlow keeps
/// its version apart from SQLFlow's: its build names its own in `SQLFLOW_PRODUCT_VERSION`, and the servers it ships
/// report that. Built without one, they report SQLFlow's, the crate version.
pub fn version() -> &'static str {
    product_or_crate(option_env!("SQLFLOW_PRODUCT_VERSION"), env!("CARGO_PKG_VERSION"))
}

/// The product's version when its build names one, the crate's otherwise. A blank name names none.
fn product_or_crate(product: Option<&'static str>, crate_version: &'static str) -> &'static str {
    match product.map(str::trim) {
        Some(named) if !named.is_empty() => named,
        _ => crate_version,
    }
}

#[cfg(test)]
mod version_tests {
    use super::product_or_crate;

    #[test]
    fn a_product_reports_its_own_version_and_sqlflow_its_crate_version() {
        assert_eq!(product_or_crate(Some("1.0.15"), "3.0.0"), "1.0.15");
        assert_eq!(product_or_crate(Some(" 1.0.15\n"), "3.0.0"), "1.0.15");
        assert_eq!(product_or_crate(Some(""), "3.0.0"), "3.0.0");
        assert_eq!(product_or_crate(Some("  "), "3.0.0"), "3.0.0");
        assert_eq!(product_or_crate(None, "3.0.0"), "3.0.0");
    }
}
