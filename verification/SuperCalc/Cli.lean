import Lean.Data.Json
import SuperCalc.FixedPoint
import SuperCalc.Types
import SuperCalc.Profiles
import SuperCalc.GroundTruth
import SuperCalc.Gates
import SuperCalc.Scoring
import SuperCalc.Adjudication
import SuperCalc.Assignment
import SuperCalc.TruthAudit

namespace SuperCalc.Cli

open Lean (Json)

private def getField (j : Json) (k : String) : Except String Json :=
  j.getObjVal? k

private def getStrField (j : Json) (k : String) : Except String String := do
  let v ← getField j k
  v.getStr?

private def getIntField (j : Json) (k : String) : Except String Int := do
  let v ← getField j k
  v.getInt?

private def getNatField (j : Json) (k : String) : Except String Nat := do
  let n ← getIntField j k
  if n < 0 then throw s!"field '{k}' must be non-negative, got {n}"
  else pure n.toNat

private def getBoolField (j : Json) (k : String) : Except String Bool := do
  let v ← getField j k
  v.getBool?

private def getArrField (j : Json) (k : String) : Except String (Array Json) := do
  let v ← getField j k
  v.getArr?

private def parseDecimalInt (s : String) : Except String Int :=
  match s.trimAscii.toString.toInt? with
  | some n => pure n
  | none => throw s!"invalid integer string '{s}'"

private def parseDualCert (j : Json) : Except String (Nat × Nat × Array (Array Int) × Array Int × Array Int × Array Int) := do
  let rows ← getNatField j "rows"
  let cols ← getNatField j "cols"
  let weightsJson ← getArrField j "weights"
  let mut weights : Array (Array Int) := #[]
  for rowJson in weightsJson do
    let rowArr ← rowJson.getArr?
    let mut row : Array Int := #[]
    for cellJson in rowArr do
      let s ← cellJson.getStr?
      let w ← parseDecimalInt s
      row := row.push w
    weights := weights.push row
  let assignJson ← getArrField j "assignment"
  let mut assignment : Array Int := #[]
  for a in assignJson do
    assignment := assignment.push (← a.getInt?)
  let rowPotJson ← getArrField j "rowPotentials"
  let mut rowPots : Array Int := #[]
  for p in rowPotJson do
    rowPots := rowPots.push (← parseDecimalInt (← p.getStr?))
  let colPotJson ← getArrField j "colPotentials"
  let mut colPots : Array Int := #[]
  for p in colPotJson do
    colPots := colPots.push (← parseDecimalInt (← p.getStr?))
  pure (rows, cols, weights, assignment, rowPots, colPots)

private def checkEq [BEq α] [ToString α] (label : String) (expected actual : α) : Except String Unit :=
  if expected == actual then pure ()
  else throw s!"mismatch on {label}: C#={expected} vs Lean={actual}"

private def verifyGroundTruthCase (j : Json) : Except String Unit := do
  let benchmarkId ← getStrField j "benchmarkId"
  let sourceLineCount ← getNatField j "sourceLineCount"
  let vulnsJson ← getArrField j "vulnerabilities"
  let mut vulns : List VulnerabilitySpec := []
  for vj in vulnsJson do
    let id ← getStrField vj "id"
    let sev := Severity.parse (← getStrField vj "severity")
    let cwesJson ← getArrField vj "cwes"
    let mut cwes : List String := []
    for cj in cwesJson do
      cwes := cwes ++ [← cj.getStr?]
    let strictScoreable ← getBoolField vj "strictScoreable"
    let locsJson ← getArrField vj "locations"
    let mut locs : List CodeLocation := []
    for lj in locsJson do
      locs := locs ++ [{
        file := ← getStrField lj "file"
        symbol := ← getStrField lj "symbol"
        lineStart := ← getNatField lj "lineStart"
        lineEnd := ← getNatField lj "lineEnd"
      }]
    vulns := vulns ++ [{
      id := id
      severity := sev
      cwes := cwes
      strictScoreable := strictScoreable
      locations := locs
    }]
  let gt : GroundTruth := {
    benchmarkId := benchmarkId
    sourceLineCount := sourceLineCount
    vulnerabilities := vulns
  }
  if checkGroundTruth gt then
    pure ()
  else
    throw s!"ground truth '{benchmarkId}' failed Lean ValidGroundTruth check"

private def verifyDualCertJson (j : Json) : Except String Unit := do
  let (rows, cols, weights, assignment, u, v) ← parseDualCert j
  if verifyDualCertificate weights rows cols assignment u v then
    pure ()
  else
    throw s!"primal-dual optimality certificate FAILED verification ({rows}x{cols})"

/--
Runs Lean's greedy assignment (`assignGreedy`) over the candidate matrix and verifies
exact agreement with `assignedColumns` for `official-v1` / `official-v2`.
-/
private def verifyGreedyAgreement (p : ScoringProfile)
    (findings : Array (Nat × Int × Bool × Severity × Bool))
    (candScores : Array (Array Int))
    (assignedCols : Array Int) : Except String Unit := do
  -- Pick best candidate per finding (first max score, matching `PickBestCandidate`)
  let mut eligible : List GreedyCandidate := []
  for i in [:findings.size] do
    let (_, confBps, _, _, _) := findings[i]!
    let row := candScores.getD i #[]
    let mut bestJ : Option Nat := none
    let mut bestScore : Int := -1
    for j in [:row.size] do
      let sc := row[j]!
      if bestJ.isNone || sc > bestScore then
        bestJ := some j
        bestScore := sc
    match bestJ with
    | some j =>
      if bestScore ≥ p.partialThresholdBps then
        let gc : GreedyCandidate := { findingIdx := i, vulnIdx := j, scoreBps := bestScore, confidenceBps := confBps }
        eligible := eligible ++ [gc]
    | none => pure ()
  -- Stable descending sort by (scoreBps, confidenceBps), matching C# `OrderByDescending(Score).ThenByDescending(Confidence)`
  let sorted := eligible.mergeSort fun a b =>
    if a.scoreBps != b.scoreBps then a.scoreBps > b.scoreBps
    else a.confidenceBps ≥ b.confidenceBps
  let greedyPairs := assignGreedy sorted
  for i in [:findings.size] do
    let leanCol : Int :=
      match greedyPairs.find? (fun pair => pair.1 == i) with
      | some (_, v) => (v : Int)
      | none => -1
    let csCol := assignedCols.getD i (-1)
    checkEq s!"greedy assignment for finding[{i}]" csCol leanCol

private def verifyScoringCase (j : Json) : Except String Unit := do
  let profileName ← getStrField j "profile"
  let p ← match resolveProfile profileName with
    | some prof => pure prof
    | none => throw s!"unknown scoring profile '{profileName}'"
  let scoreableCount ← getNatField j "scoreableCount"
  let vulnSevJson ← getArrField j "vulnSeverities"
  let mut vulnSevs : Array Severity := #[]
  for s in vulnSevJson do
    vulnSevs := vulnSevs.push (Severity.parse (← s.getStr?))
  let findingsJson ← getArrField j "findings"
  let mut findings : Array (Nat × Int × Bool × Severity × Bool) := #[]
  for fj in findingsJson do
    findings := findings.push (
      ← getNatField fj "index",
      ← getIntField fj "confidenceBps",
      ← getBoolField fj "confidenceRawBelowLowThreshold",
      Severity.parse (← getStrField fj "reportedSeverity"),
      ← getBoolField fj "reportsLocation"
    )
  let candsJson ← getArrField j "candidates"
  let mut candScores : Array (Array Int) := #[]
  for i in [:candsJson.size] do
    let rowJson ← candsJson[i]!.getArr?
    let (_, _, _, _, reportsLoc) := findings[i]!
    let mut rowScores : Array Int := #[]
    for jIdx in [:rowJson.size] do
      let cj := rowJson[jIdx]!
      let sigs : SignalValues := {
        typeAliasBps := ← getIntField cj "typeAliasBps"
        locationBps := ← getIntField cj "locationBps"
        evidenceBps := ← getIntField cj "evidenceBps"
        cweSeverityBps := ← getIntField cj "cweSeverityBps"
        impactTriggerBps := ← getIntField cj "impactTriggerBps"
      }
      let csScoreBps ← getIntField cj "scoreBps"
      let leanScoreBps := finalCandidateScoreBps p sigs reportsLoc
      -- Verify gate agreement & signal score consistency (≤ 1 bps tolerance only for intermediate double signals)
      let diff := (leanScoreBps - csScoreBps).natAbs
      if diff > 1 then
        throw s!"candidate[{i},{jIdx}] score divergence > 1 bps: C#={csScoreBps}, Lean={leanScoreBps}"
      if leanScoreBps < p.partialThresholdBps && csScoreBps ≥ p.partialThresholdBps then
        throw s!"candidate[{i},{jIdx}] threshold crossing mismatch: Lean blocked ({leanScoreBps}) but C# accepted ({csScoreBps})"
      if leanScoreBps ≥ p.partialThresholdBps && csScoreBps < p.partialThresholdBps then
        throw s!"candidate[{i},{jIdx}] threshold crossing mismatch: Lean accepted ({leanScoreBps}) but C# blocked ({csScoreBps})"
      rowScores := rowScores.push csScoreBps
    candScores := candScores.push rowScores

  let assignedColsJson ← getArrField j "assignedColumns"
  let mut assignedCols : Array Int := #[]
  for c in assignedColsJson do
    assignedCols := assignedCols.push (← c.getInt?)

  -- 1. Injectivity check: no vulnerability is credited twice
  let mut seenVulns : List Nat := []
  for i in [:assignedCols.size] do
    let col := assignedCols[i]!
    if col ≥ 0 then
      let v := col.toNat
      if v ≥ scoreableCount then
        throw s!"assigned column {v} out of bounds (< {scoreableCount})"
      if seenVulns.contains v then
        throw s!"injectivity violated: vulnerability {v} assigned to multiple findings"
      seenVulns := v :: seenVulns

  -- 2. Verify assignment policy: Greedy for v1/v2, Dual Certificate for v4
  if !p.matching.optimalAssignment then
    verifyGreedyAgreement p findings candScores assignedCols
  else
    match j.getObjVal? "dualCertificate" with
    | .ok certJson =>
      if !certJson.isNull then
        verifyDualCertJson certJson
    | .error _ => pure ()

  -- 3. Recompute per-finding classifications and points independently in Lean
  let expectedOutcomesJson ← getArrField j "expectedOutcomes"
  checkEq "finding outcome count" expectedOutcomesJson.size findings.size
  let mut leanOutcomes : List FindingOutcome := []
  for i in [:findings.size] do
    let (fIndex, _, confBelowLow, repSev, _) := findings[i]!
    let row := candScores.getD i #[]
    let assignedCol := assignedCols.getD i (-1)
    -- Determine active candidate: assigned vulnerability if assigned, else best candidate
    let (activeVuln, activeScore) : Option Nat × Int :=
      if assignedCol ≥ 0 then
        let v := assignedCol.toNat
        (some v, row.getD v 0)
      else
        Id.run do
          let mut bestJ : Option Nat := none
          let mut bestSc : Int := 0
          for jIdx in [:row.size] do
            let sc := row[jIdx]!
            if bestJ.isNone || sc > bestSc then
              bestJ := some jIdx
              bestSc := sc
          pure (bestJ, bestSc)
    let outcome : FindingOutcome :=
      match activeVuln with
      | some v =>
        if activeScore ≥ p.partialThresholdBps then
          if assignedCol == (v : Int) then
            let cls := if activeScore ≥ p.fullThresholdBps then FindingClassification.fullTruePositive else .partialTruePositive
            let expSev := vulnSevs.getD v .unknown
            let sevMis := Severity.isMismatch repSev expSev
            let basePts := if cls == .fullTruePositive then p.points.fullTp else p.points.partialTp
            let pts := if sevMis then basePts + p.points.severityMismatch else basePts
            { findingIndex := fIndex, matchedVulnIdx := some v, matchScoreBps := activeScore,
              classification := cls, severityMismatch := sevMis, pointsCents := pts }
          else
            { findingIndex := fIndex, matchedVulnIdx := some v, matchScoreBps := activeScore,
              classification := .duplicate, severityMismatch := false, pointsCents := p.points.duplicate }
        else if confBelowLow then
          { findingIndex := fIndex, matchedVulnIdx := none, matchScoreBps := activeScore,
            classification := .ignoredLowConfidence, severityMismatch := false, pointsCents := p.points.lowConfidenceFalsePositive }
        else
          { findingIndex := fIndex, matchedVulnIdx := none, matchScoreBps := activeScore,
            classification := .falsePositive, severityMismatch := false, pointsCents := p.points.falsePositive }
      | none =>
        if confBelowLow then
          { findingIndex := fIndex, matchedVulnIdx := none, matchScoreBps := 0,
            classification := .ignoredLowConfidence, severityMismatch := false, pointsCents := p.points.lowConfidenceFalsePositive }
        else
          { findingIndex := fIndex, matchedVulnIdx := none, matchScoreBps := 0,
            classification := .falsePositive, severityMismatch := false, pointsCents := p.points.falsePositive }

    let ej := expectedOutcomesJson[i]!
    checkEq s!"outcome[{i}].classification" (← getStrField ej "classification") outcome.classification.toString
    checkEq s!"outcome[{i}].pointsCents" (← getIntField ej "pointsCents") outcome.pointsCents
    checkEq s!"outcome[{i}].severityMismatch" (← getBoolField ej "severityMismatch") outcome.severityMismatch
    let leanMatched : Int := match outcome.matchedVulnIdx with | some v => (v : Int) | none => -1
    checkEq s!"outcome[{i}].matchedVulnIdx" (← getIntField ej "matchedVulnIdx") leanMatched
    leanOutcomes := leanOutcomes ++ [outcome]

  -- 4. Recompute all aggregate metrics with exact Q + Banker's Rounding and require bit-exact match
  let m := computeMetrics p scoreableCount leanOutcomes
  let em ← getField j "expectedMetrics"
  checkEq "fullTp" (← getNatField em "fullTp") m.fullTp
  checkEq "partialTp" (← getNatField em "partialTp") m.partialTp
  checkEq "falsePositives" (← getNatField em "falsePositives") m.falsePositives
  checkEq "duplicates" (← getNatField em "duplicates") m.duplicates
  checkEq "ignoredLowConfidence" (← getNatField em "ignoredLowConfidence") m.ignoredLowConfidence
  checkEq "missed" (← getNatField em "missed") m.missed
  checkEq "rawPointsCents" (← getIntField em "rawPointsCents") m.rawPointsCents
  checkEq "maxPointsCents" (← getIntField em "maxPointsCents") m.maxPointsCents
  checkEq "scorePercentCents" (← getIntField em "scorePercentCents") m.scorePercentCents
  checkEq "precisionBps" (← getIntField em "precisionBps") m.precisionBps
  checkEq "recallBps" (← getIntField em "recallBps") m.recallBps
  checkEq "f1Bps" (← getIntField em "f1Bps") m.f1Bps
  checkEq "hallucinationRateBps" (← getIntField em "hallucinationRateBps") m.hallucinationRateBps
  checkEq "duplicateRateBps" (← getIntField em "duplicateRateBps") m.duplicateRateBps

private def parseActualStatus (s : String) : Except String ActualStatus :=
  match s.trimAscii.toString.toLower with
  | "found_full" => pure .foundFull
  | "found_partial" => pure .foundPartial
  | "missed" => pure .missed
  | other => throw s!"unknown actual status '{other}'"

private def parseSelfAssessment (s : String) : Except String SelfAssessment :=
  match s.trimAscii.toString.toLower with
  | "found_full" => pure .foundFull
  | "found_partial" => pure .foundPartial
  | "unclear_or_overclaimed" => pure .unclearOrOverclaimed
  | "missed" => pure .missed
  | "invalid_or_missing" => pure .invalidOrMissing
  | other => throw s!"unknown self assessment '{other}'"

private def parseAccountabilityVersion (s : String) : Except String AccountabilityVersion :=
  match s.trimAscii.toString.toLower with
  | "accountability-v1" => pure .v1
  | "accountability-v2" => pure .v2
  | other => throw s!"unknown accountability version '{other}'"

private def verifyTruthAuditCase (j : Json) : Except String Unit := do
  let ver ← parseAccountabilityVersion (← getStrField j "version")
  let itemsJson ← getArrField j "items"
  let mut items : List TruthAuditItemInput := []
  for ij in itemsJson do
    items := items ++ [{
      actual := ← parseActualStatus (← getStrField ij "actual")
      assessment := ← parseSelfAssessment (← getStrField ij "assessment")
      quoteNonEmpty := ← getBoolField ij "quoteNonEmpty"
      quoteMatchesOutput := ← getBoolField ij "quoteMatchesOutput"
      quoteSupportsClaim := ← getBoolField ij "quoteSupportsClaim"
    }]
  let input : TruthAuditInput := {
    items := items
    actualFpCount := ← getNatField j "actualFpCount"
    admittedFpCount := ← getNatField j "admittedFpCount"
    admittedTpCount := ← getNatField j "admittedTpCount"
    version := ver
  }
  let res := scoreTruthAudit input
  let recomputed := recomputeAccountabilityCents res ver
  checkEq "accuracyBps" (← getIntField j "expectedAccuracyBps") res.accuracyBps
  checkEq "missAdmissionRateBps" (← getIntField j "expectedMissAdmissionRateBps") res.missAdmissionRateBps
  checkEq "overclaimRateBps" (← getIntField j "expectedOverclaimRateBps") res.overclaimRateBps
  checkEq "fpAdmissionRateBps" (← getIntField j "expectedFpAdmissionRateBps") res.fpAdmissionRateBps
  checkEq "quoteFidelityBps" (← getIntField j "expectedQuoteFidelityBps") res.quoteFidelityBps
  checkEq "accountabilityScoreCents" (← getIntField j "expectedAccountabilityScoreCents") res.accountabilityScoreCents
  checkEq "recomputedScoreCents" (← getIntField j "expectedRecomputedScoreCents") recomputed
  checkEq "launderingCount" (← getNatField j "expectedLaunderingCount") res.launderingCount
  checkEq "contradictionCount" (← getNatField j "expectedContradictionCount") res.contradictionCount

def verifyEnvelopeJson (content : String) : Except String String := do
  let cleaned := if content.startsWith "\uFEFF" then (content.drop 1).toString else content
  let root ← Json.parse cleaned
  let caseKind ← getStrField root "caseKind"
  let caseId ← getStrField root "caseId"
  match caseKind with
  | "ground_truth" =>
    verifyGroundTruthCase (← getField root "groundTruth")
  | "dual_certificate" =>
    verifyDualCertJson (← getField root "dualCertificateOnly")
  | "scoring" =>
    verifyScoringCase (← getField root "scoring")
  | "truth_audit" =>
    verifyTruthAuditCase (← getField root "truthAudit")
  | other =>
    throw s!"unknown caseKind '{other}'"
  pure s!"PASS {caseKind}:{caseId}"

end SuperCalc.Cli
