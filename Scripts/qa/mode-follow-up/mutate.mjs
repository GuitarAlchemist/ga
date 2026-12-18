import fs from 'node:fs';
const [path, name] = process.argv.slice(2);
const cases = {
  "wrong-mode": [
    "mode = MajorModeNames[offset];",
    "mode = \"Major\";"
  ],
  "wrong-order": [
    "notes = [.. original.Skip(offset), .. original.Take(offset)];",
    "notes = [original[offset], .. original.Skip(offset + 1).Concat(original.Take(offset)).Reverse()];"
  ],
  "stale-context": [
    "var prior = history.LastOrDefault(turn => turn.Role.Equals(\"user\", StringComparison.OrdinalIgnoreCase));",
    "var prior = history.LastOrDefault(turn => turn.Role.Equals(\"user\", StringComparison.OrdinalIgnoreCase) && PriorMajorScaleQuestion.IsMatch(turn.Content));"
  ],
  "wrong-visible-answer": [
    "Result = $\"{tonic} {mode.ToLowerInvariant()}: {string.Join(\" – \", notes)}.\",",
    "Result = \"D major: D – E – F# – G – A – B – C#.\","
  ]
};
const replacement = cases[name];
if (!replacement) throw new Error("Unknown mutation");
const [before, after] = replacement;
const source = fs.readFileSync(path, "utf8");
if (source.split(before).length !== 2) throw new Error("Expected exactly one source site: " + name);
fs.writeFileSync(path, source.replace(before, () => after));
