// abrun runs an A/B between two running GaApi hosts: the same case files are played against a
// base and a candidate, both arms in parallel, each run judged, and the arms compared.
//
//	abrun -base http://localhost:5232 -candidate http://localhost:5233 \
//	      -cases cases/conversations.yaml,cases/conversations2.yaml [-runs 3] [-out ab] [-no-judge]
//
// Each run of each arm writes into its own new directory, <out>/<arm>-<run>/, so a summary can
// never read output left by an earlier A/B. The summary is Markdown, printed and written to
// <out>/summary.md.
//
// Exit codes: 0 PASS (no consistent regression), 1 FAIL (a case failed in every candidate run and
// passed in every base run), 2 INCONCLUSIVE (bad input, a tool that could not run, or an arm that
// could not be measured: a failed status probe or any transport failure in either arm).
package main

import (
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"time"
)

const usage = `abrun plays the same case files against two running GaApi hosts (base and candidate, in
parallel), judges every run with the LLM judge, and compares the arms.

usage: abrun -base <url> -candidate <url> -cases <a.yaml,b.yaml> [flags]

The summary lists, per arm and run, the cases passed per case file, the judge pass/fail/error
counts and the chord diagrams the theory oracle checked or could not read; then the cases whose
outcome differs between the arms and the cases whose answering agent differs (routing shifts).
A case is good when its checks pass and the judge does not fail it, as in evalgate.

The judge uses the Anthropic API (claude-haiku-5-5 by default) and reads GA_ANTHROPIC_API_KEY,
and GA_ANTHROPIC_WORKSPACE_ID for a key not scoped to a workspace. Cost: about $0.03 per 51 cases
per arm per run, so a 3-run A/B of the 51 cases costs about $0.18. -no-judge skips it (no cost).

convo and judge are run from -bin; build them with: go build -o bin/ ./cmd/...

Exit codes: 0 PASS, no consistent regression; 1 FAIL, a case fails in every candidate run and
passes in every base run; 2 INCONCLUSIVE, bad input, a tool that could not run, or an arm that
could not be measured (convo found the host unavailable, or a turn got no answer: refused,
timeout, non-200, cut stream). INCONCLUSIVE is never a pass.

flags:
`

type options struct {
	baseURL, candURL string
	caseFiles        []string
	runs             int
	out, bin, model  string
	judge, stream    bool
}

func main() {
	var o options
	var cases string
	flag.StringVar(&o.baseURL, "base", "", "base GaApi URL, e.g. http://localhost:5232")
	flag.StringVar(&o.candURL, "candidate", "", "candidate GaApi URL")
	flag.StringVar(&cases, "cases", "", "comma-separated case files (YAML)")
	flag.IntVar(&o.runs, "runs", 1, "runs per arm")
	flag.StringVar(&o.out, "out", "ab-"+time.Now().Format("20060102-150405"), "output directory; each run writes into a new <out>/<arm>-<run>/")
	flag.StringVar(&o.bin, "bin", "", "directory holding convo and judge (default: the directory of abrun)")
	flag.StringVar(&o.model, "judge-model", "claude-haiku-5-5", "judge model (API backend)")
	noJudge := flag.Bool("no-judge", false, "skip the LLM judge (deterministic checks only, no API cost)")
	flag.BoolVar(&o.stream, "stream", true, "ask through the SSE endpoint, the path users take (convo -stream)")
	flag.Usage = func() {
		fmt.Fprint(flag.CommandLine.Output(), usage)
		flag.PrintDefaults()
	}
	flag.Parse()
	o.judge = !*noJudge
	for _, c := range strings.Split(cases, ",") {
		if c = strings.TrimSpace(c); c != "" {
			o.caseFiles = append(o.caseFiles, c)
		}
	}

	if err := o.validate(); err != nil {
		fmt.Fprintln(os.Stderr, "abrun:", err)
		fmt.Fprintln(os.Stderr, "run abrun -h for usage")
		os.Exit(2)
	}
	code, err := run(o)
	if err != nil {
		fmt.Fprintln(os.Stderr, "abrun: INCONCLUSIVE:", err)
		os.Exit(2)
	}
	os.Exit(code)
}

func (o *options) validate() error {
	if o.baseURL == "" || o.candURL == "" || len(o.caseFiles) == 0 {
		return errors.New("-base, -candidate and -cases are required")
	}
	if o.runs < 1 {
		return errors.New("-runs must be at least 1")
	}
	seen := map[string]bool{}
	for _, f := range o.caseFiles {
		if _, err := os.Stat(f); err != nil {
			return err
		}
		n := setName(f)
		if seen[n] {
			return fmt.Errorf("two case files are named %q; their outputs would collide", n)
		}
		seen[n] = true
	}
	if o.judge && os.Getenv("GA_ANTHROPIC_API_KEY") == "" {
		return errors.New("GA_ANTHROPIC_API_KEY not set (or pass -no-judge)")
	}
	if o.bin == "" {
		exe, err := os.Executable()
		if err != nil {
			return err
		}
		o.bin = filepath.Dir(exe)
	}
	// exec.Command looks a bare name ("convo", from -bin .) up on PATH, not in this directory.
	abs, err := filepath.Abs(o.bin)
	if err != nil {
		return err
	}
	o.bin = abs
	for _, tool := range []string{"convo", "judge"} {
		if !o.judge && tool == "judge" {
			continue
		}
		if _, err := os.Stat(toolPath(o.bin, tool)); err != nil {
			return fmt.Errorf("%s not found in %s; build with go build -o bin/ ./cmd/... and run bin/abrun, or pass -bin", tool, o.bin)
		}
	}
	return nil
}

// setName is the label of a case file in the summary and the name of its outputs.
func setName(path string) string {
	return strings.TrimSuffix(filepath.Base(path), filepath.Ext(path))
}

func toolPath(dir, name string) string {
	if runtime.GOOS == "windows" {
		name += ".exe"
	}
	return filepath.Join(dir, name)
}

func run(o options) (int, error) {
	if err := os.MkdirAll(o.out, 0o755); err != nil {
		return 2, err
	}
	sets := make([]string, len(o.caseFiles))
	for i, f := range o.caseFiles {
		sets[i] = setName(f)
	}

	arms := []struct{ name, url string }{{"base", o.baseURL}, {"candidate", o.candURL}}
	results := make([][]armRun, len(arms))
	errs := make([]error, len(arms))
	var wg sync.WaitGroup
	for i, a := range arms {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for r := 1; r <= o.runs; r++ {
				ar, err := playRun(o, a.name, a.url, r, sets)
				if err != nil {
					errs[i] = fmt.Errorf("%s run %d: %w", a.name, r, err)
					return
				}
				results[i] = append(results[i], ar)
			}
		}()
	}
	wg.Wait()
	if err := errors.Join(errs...); err != nil {
		return 2, err
	}

	f, err := os.Create(filepath.Join(o.out, "summary.md"))
	if err != nil {
		return 2, err
	}
	defer f.Close()
	cmp := compare(results[0], results[1])
	writeSummary(io.MultiWriter(os.Stdout, f), header{o.baseURL, o.candURL, o.caseFiles, o.out, o.judge}, sets, results[0], results[1], cmp)
	return decide(results[0], results[1], cmp).ExitCode(), nil
}

// playRun plays every case file against url, then judges the outputs, in a new directory.
func playRun(o options, arm, url string, index int, sets []string) (armRun, error) {
	dir := filepath.Join(o.out, fmt.Sprintf("%s-%d", arm, index))
	// Mkdir, not MkdirAll: an existing directory may hold an older run's output.
	if err := os.Mkdir(dir, 0o755); err != nil {
		return armRun{}, fmt.Errorf("%w (choose a new -out)", err)
	}
	var outputs []string
	for i, cf := range o.caseFiles {
		outJSON := filepath.Join(dir, sets[i]+".json")
		args := []string{url, cf, outJSON}
		if o.stream {
			args = append([]string{"-stream"}, args...)
		}
		fmt.Fprintf(os.Stderr, "%s run %d: %s\n", arm, index, sets[i])
		// convo exits 1 when a case fails, which is a result; 2 (INCONCLUSIVE: host unavailable or
		// a transport failure) stops the arm, so the A/B is INCONCLUSIVE too.
		if err := runTool(toolPath(o.bin, "convo"), args, filepath.Join(dir, sets[i]+".log"), 1); err != nil {
			return armRun{}, err
		}
		if _, err := os.Stat(outJSON); err != nil {
			return armRun{}, fmt.Errorf("convo wrote no output for %s: %w", sets[i], err)
		}
		outputs = append(outputs, outJSON)
	}
	if o.judge {
		fmt.Fprintf(os.Stderr, "%s run %d: judge\n", arm, index)
		args := append([]string{"-backend", "api", "-model", o.model, "-out", filepath.Join(dir, "judge.jsonl")}, outputs...)
		if err := runTool(toolPath(o.bin, "judge"), args, filepath.Join(dir, "judge.log"), 0); err != nil {
			return armRun{}, err
		}
	}
	return loadArmRun(dir, arm, index, sets, o.judge)
}

// runTool runs a tool with its output in logPath; an exit code above okUpTo is an error.
func runTool(path string, args []string, logPath string, okUpTo int) error {
	log, err := os.Create(logPath)
	if err != nil {
		return err
	}
	defer log.Close()
	cmd := exec.Command(path, args...)
	cmd.Stdout, cmd.Stderr = log, log
	err = cmd.Run()
	var exit *exec.ExitError
	if errors.As(err, &exit) && exit.ExitCode() <= okUpTo {
		return nil
	}
	if err != nil {
		return fmt.Errorf("%s: %w (see %s)", filepath.Base(path), err, logPath)
	}
	return nil
}
