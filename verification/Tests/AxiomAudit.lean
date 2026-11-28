import SuperCalc

/-!
Axiom Audit: prints the exact axiom dependencies of all headline theorems.
CI verifies that NO `sorryAx` and NO custom axioms appear in the output
(only Lean's standard foundational axioms `propext`, `Classical.choice`, `Quot.sound`
and `Lean.ofReduceBool` / `Lean.trustCompiler` for `bv_decide` bit-blasting certificates).
-/

#print axioms SuperCalc.allOfficialProfiles_valid
#print axioms SuperCalc.checkGroundTruth_sound
#print axioms SuperCalc.v2_no_loc_no_ev_blocks_tp
#print axioms SuperCalc.v2_weak_alias_and_evidence_blocks_tp
#print axioms SuperCalc.v3_wrong_reported_location_blocks_tp
#print axioms SuperCalc.precisionQ_bounds
#print axioms SuperCalc.recallQ_bounds
#print axioms SuperCalc.f1Q_bounds
#print axioms SuperCalc.fp_never_improves_precision
#print axioms SuperCalc.fullTp_never_worsens_precision
#print axioms SuperCalc.partialTp_precision_monotone_iff
#print axioms SuperCalc.computeMetrics_bounds
#print axioms SuperCalc.dedup_at_most_one_tp_per_vuln
#print axioms SuperCalc.adjudicated_never_official_comparable
#print axioms SuperCalc.injective_assignedCount_le_cols
#print axioms SuperCalc.assignGreedy_vulns_nodup
#print axioms SuperCalc.v3_scalar_weights_not_lexicographic
#print axioms SuperCalc.lexEncode_strict_mono
#print axioms SuperCalc.dual_certificate_implies_optimal
#print axioms SuperCalc.overclaim_implies_not_correct
#print axioms SuperCalc.laundering_implies_not_correct
#print axioms SuperCalc.scoreTruthAudit_bounds
#print axioms SuperCalc.recompute_equals_score
#print axioms SuperCalc.v2_honest_audit_achieves_100
#print axioms SuperCalc.v1_partial_ceiling_vs_v2
#print axioms SuperCalc.run3_non_interference
#print axioms SuperCalc.diagnostics_non_interference
#print axioms SuperCalc.incomplete_runs_never_primary
#print axioms SuperCalc.profile_isolation
#print axioms SuperCalc.blind_runs_independent_of_ground_truth
#print axioms SuperCalc.Vulnerabilities.sc_v3_016_underflow_witness
#print axioms SuperCalc.Vulnerabilities.sc_v3_016_underflow_range
#print axioms SuperCalc.Vulnerabilities.sc_v3_016_fix_prevents_underflow
#print axioms SuperCalc.Vulnerabilities.sc_v3_002_safe_up_to_20
#print axioms SuperCalc.Vulnerabilities.sc_v3_002_overflows_at_21
#print axioms SuperCalc.Vulnerabilities.sc_v3_002_overflows_for_all_ge_21
#print axioms SuperCalc.Vulnerabilities.sc_v3_020_empty_triggers_div_zero
#print axioms SuperCalc.Vulnerabilities.sc_v3_020_leading_space_triggers_div_zero
#print axioms SuperCalc.Vulnerabilities.sc_v3_020_leading_tab_triggers_div_zero
#print axioms SuperCalc.Vulnerabilities.sc_v3_020_safe_iff
#print axioms SuperCalc.Vulnerabilities.sc_v3_007_backdoor_reachable_without_secret
#print axioms SuperCalc.Vulnerabilities.sc_v3_014_authenticated_is_permanent
