//go:build !windows

package main

import "time"

var clockStart = time.Now()

// clockUs returns a monotonic timestamp in microseconds.
func clockUs() float64 { return float64(time.Since(clockStart).Nanoseconds()) / 1000 }
