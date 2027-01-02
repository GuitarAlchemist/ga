//go:build windows

package main

import (
	"syscall"
	"unsafe"
)

// Go's monotonic clock on Windows ticks at ~0.5 ms, too coarse for sub-millisecond
// queries; QueryPerformanceCounter is what .NET's Stopwatch uses on the C# side.
var (
	kernel32 = syscall.NewLazyDLL("kernel32.dll")
	qpcProc  = kernel32.NewProc("QueryPerformanceCounter")
	qpfProc  = kernel32.NewProc("QueryPerformanceFrequency")
	qpcFreq  = func() float64 {
		var f int64
		qpfProc.Call(uintptr(unsafe.Pointer(&f)))
		return float64(f)
	}()
)

// Keep the machine awake while a measurement runs (ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
// released automatically when the process exits. A sleep in the middle of the first
// exact-scan run invalidated it, so every run now holds this request.
func init() {
	kernel32.NewProc("SetThreadExecutionState").Call(uintptr(0x80000000 | 0x00000001))
}

// clockUs returns a high-resolution timestamp in microseconds.
func clockUs() float64 {
	var c int64
	qpcProc.Call(uintptr(unsafe.Pointer(&c)))
	return float64(c) * 1e6 / qpcFreq
}
