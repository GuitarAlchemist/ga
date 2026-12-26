//go:build windows

package main

import (
	"syscall"
	"time"
	"unsafe"
)

// On this Windows host time.Now() advances in ~0.5 ms steps (measured:
// minimum non-zero delta 493 µs), which would quantize every sub-millisecond
// latency. QueryPerformanceCounter has sub-microsecond resolution.
var (
	kernel32  = syscall.NewLazyDLL("kernel32.dll")
	qpc       = kernel32.NewProc("QueryPerformanceCounter")
	qpf       = kernel32.NewProc("QueryPerformanceFrequency")
	qpcFreqHz = func() int64 {
		var f int64
		qpf.Call(uintptr(unsafe.Pointer(&f)))
		return f
	}()
)

// hrNow returns a high-resolution monotonic tick count.
func hrNow() int64 {
	var c int64
	qpc.Call(uintptr(unsafe.Pointer(&c)))
	return c
}

// hrSince converts the ticks elapsed since start into a duration.
func hrSince(start int64) time.Duration {
	d := hrNow() - start
	return time.Duration(d * int64(time.Second) / qpcFreqHz)
}
