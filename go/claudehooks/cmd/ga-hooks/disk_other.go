//go:build !windows && !linux && !darwin

package main

import "errors"

// diskFree is unknown here; the session banner then prints no disk line.
func diskFree(string) (uint64, error) {
	return 0, errors.New("free space not available on this platform")
}
