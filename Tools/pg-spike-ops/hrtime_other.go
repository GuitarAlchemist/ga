//go:build !windows

package main

import "time"

var hrEpoch = time.Now()

// hrNow returns monotonic nanoseconds since process start.
func hrNow() int64 { return int64(time.Since(hrEpoch)) }

// hrSince returns the duration elapsed since start.
func hrSince(start int64) time.Duration { return time.Duration(hrNow() - start) }
