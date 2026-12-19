//! A host's narrowing of SQLFlow's own flow censuses, registered as a module registers a census file. It changes what
//! every census of the process reads, so it is tested here, in a process of its own, in one test.

use sqlflow_lang::census::{self, Census, CensusKind};

#[test]
fn a_registered_narrowing_narrows_every_census_of_sqlflow_s_flow_kinds_until_it_is_removed() {
    let offered = |c: &Census| {
        c.entries
            .iter()
            .find(|e| e.path == "source.type")
            .and_then(|e| e.enum_values.clone())
            .unwrap_or_default()
    };
    assert!(offered(&Census::for_flow_type(None)).iter().any(|v| v == "duckdb"));

    // Registered through the same call as a module's census, naming no kind of its own.
    let kind = census::register(
        r#"{ "narrow": { "values": { "source.type": ["duckdb", "delta"] }, "keys": ["source.options.query"] } }"#,
    )
    .expect("a narrowing registers");
    assert_eq!(kind, CensusKind::Narrowing);
    assert!(census::narrowing().is_some());
    assert!(!census::registered_kinds().contains(&CensusKind::Narrowing), "it describes no document");

    let file_flow = Census::for_flow_type(None);
    assert!(!offered(&file_flow).iter().any(|v| v == "duckdb" || v == "delta"));
    assert!(!file_flow.entries.iter().any(|e| e.path == "source.options.query"));
    assert!(offered(&file_flow).iter().any(|v| v == "csv"));

    // A file is either a narrowing or a census of a kind, never both.
    let both = census::register(r#"{ "flowType": "thing", "keys": [], "narrow": { "keys": ["source.options.query"] } }"#);
    assert!(both.expect_err("refused").contains("names no flowType"));

    // Removed, SQLFlow's census is whole again.
    assert!(census::unregister(&CensusKind::Narrowing));
    assert!(census::narrowing().is_none());
    assert!(offered(&Census::for_flow_type(None)).iter().any(|v| v == "duckdb"));
    assert!(!census::unregister(&CensusKind::Narrowing), "nothing left to remove");
}
