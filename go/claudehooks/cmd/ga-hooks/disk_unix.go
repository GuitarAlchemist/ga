//go:build linux || darwin

package main

import "syscall"

// diskFree is the space free to an unprivileged user on the volume holding path.
func diskFree(path string) (uint64, error) {
	var st syscall.Statfs_t
	if err := syscall.Statfs(path, &st); err != nil {
		return 0, err
	}
	return st.Bavail * uint64(st.Bsize), nil
}
