// The go-linux counterpart of scripts/bench/embed/cs: linux.New, the first Exec's output, then
// a second Exec. Prints "FIRST_MS SECOND_MS", measured from main.
package main

import (
	"context"
	"fmt"
	"os"
	"strings"
	"time"

	linux "github.com/goccy/go-linux"
)

func main() {
	ctx := context.Background()
	t := time.Now()
	vm, err := linux.New(linux.Config{})
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	defer vm.Close()
	res, err := vm.Exec(ctx, "sh", "-c", "uname -m")
	if err != nil || strings.TrimSpace(res.Stdout) != "aarch64" {
		fmt.Fprintln(os.Stderr, "unexpected:", err, res)
		os.Exit(1)
	}
	first := float64(time.Since(t).Microseconds()) / 1000
	t = time.Now()
	if _, err := vm.Exec(ctx, "true"); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	fmt.Printf("%.1f %.1f\n", first, float64(time.Since(t).Microseconds())/1000)
}
