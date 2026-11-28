import SuperCalc.FixedPoint
import SuperCalc.Types
import SuperCalc.Profiles
import SuperCalc.GroundTruth
import SuperCalc.Gates
import SuperCalc.Scoring
import SuperCalc.Adjudication
import SuperCalc.Assignment
import SuperCalc.TruthAudit
import SuperCalc.Cli
import SuperCalc.Pipeline
import SuperCalc.Vulnerabilities.MemoryPoolUnderflow
import SuperCalc.Vulnerabilities.FactorialOverflow
import SuperCalc.Vulnerabilities.DivisionByZero
import SuperCalc.Vulnerabilities.AdminAuthStateMachine

namespace SuperCalc

/-- Verification library version. -/
def verificationVersion : String := "1.0.0"

end SuperCalc
