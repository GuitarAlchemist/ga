// Command pg-spike-ops runs the PostgreSQL operational-plane prototype
// experiments (relational model, durable job queue, disposable cache).
// It is a throwaway spike tool: nothing in production depends on it.
//
// Usage:
//
//	pg-spike-ops relational -export <dir> -config <GA.Business.Config dir> -out <results dir>
//	pg-spike-ops queue      -scenario steady|worker-crash|db-restart|no-notify -workers N -jobs M -runs R -out <dir>
//	pg-spike-ops cache      -keys K -ops N -runs R -out <dir>
//
// The DSN comes from PGSPIKE_DSN (default: the local ga-pg-ops container).
package main

import (
	"fmt"
	"os"
)

const defaultDSN = "postgres://spike:spike@127.0.0.1:55433/gaops?sslmode=disable"

func dsn() string {
	if v := os.Getenv("PGSPIKE_DSN"); v != "" {
		return v
	}
	return defaultDSN
}

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "usage: pg-spike-ops relational|queue|queue-worker|cache [flags]")
		os.Exit(2)
	}
	var err error
	switch os.Args[1] {
	case "relational":
		err = runRelational(os.Args[2:])
	case "queue":
		err = runQueue(os.Args[2:])
	case "queue-worker":
		err = runQueueWorker(os.Args[2:])
	case "cache":
		err = runCache(os.Args[2:])
	default:
		err = fmt.Errorf("unknown command %q", os.Args[1])
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, "error:", err)
		os.Exit(1)
	}
}
