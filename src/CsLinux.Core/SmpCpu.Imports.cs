using KernelSmp = LinuxWasm2Cs.KernelSmp;

namespace CsLinux;

// What every CPU of the SMP kernel imports that the UP kernel imports too: the same host serves
// it (Host takes the UP kernel's instance as its first argument and uses none of it). CPU 0 calls
// the devices; the others call only the clocks, randomness, console output, yields and the exit.
internal sealed partial class SmpCpu
{
    public int args_get(KernelSmp m, int p0, int p1) => host.args_get(null!, p0, p1);
    public int args_sizes_get(KernelSmp m, int p0, int p1) => host.args_sizes_get(null!, p0, p1);
    public int clock_time_get(KernelSmp m, int p0, long p1, int p2)
    {
        tasks.Use?.LimitKernelCode();
        return host.ClockTimeGet(p0, p2);
    }
    public int fd_close(KernelSmp m, int p0) => host.fd_close(null!, p0);
    public int fd_filestat_get(KernelSmp m, int p0, int p1) => host.fd_filestat_get(null!, p0, p1);
    public int fd_prestat_get(KernelSmp m, int p0, int p1) => host.fd_prestat_get(null!, p0, p1);
    public int fd_read(KernelSmp m, int p0, int p1, int p2, int p3) => host.fd_read(null!, p0, p1, p2, p3);
    public int fd_write(KernelSmp m, int p0, int p1, int p2, int p3) => host.fd_write(null!, p0, p1, p2, p3);
    public int path_open(KernelSmp m, int p0, int p1, int p2, int p3, int p4, long p5, long p6, int p7, int p8) => host.path_open(null!, p0, p1, p2, p3, p4, p5, p6, p7, p8);
    public int poll_oneoff(KernelSmp m, int p0, int p1, int p2, int p3) => host.poll_oneoff(null!, p0, p1, p2, p3);
    public void proc_exit(KernelSmp m, int p0) => host.proc_exit(null!, p0);
    public int random_get(KernelSmp m, int p0, int p1) => host.random_get(null!, p0, p1);
    public int sched_yield(KernelSmp m) => host.sched_yield(null!);
    public int wasm_driver_block_info(KernelSmp m, int p0, long p1) => host.wasm_driver_block_info(null!, p0, p1);
    public long wasm_driver_block_reap(KernelSmp m) => host.wasm_driver_block_reap(null!);
    public int wasm_driver_block_submit(KernelSmp m, long p0) => host.wasm_driver_block_submit(null!, p0);
    public void wasm_driver_bt_close(KernelSmp m, int p0) => host.wasm_driver_bt_close(null!, p0);
    public int wasm_driver_bt_info(KernelSmp m, int p0) => host.wasm_driver_bt_info(null!, p0);
    public int wasm_driver_bt_init(KernelSmp m) => host.wasm_driver_bt_init(null!);
    public int wasm_driver_bt_open(KernelSmp m, int p0) => host.wasm_driver_bt_open(null!, p0);
    public int wasm_driver_bt_recv(KernelSmp m, int p0, long p1, int p2) => host.wasm_driver_bt_recv(null!, p0, p1, p2);
    public int wasm_driver_bt_rx_len(KernelSmp m, int p0) => host.wasm_driver_bt_rx_len(null!, p0);
    public int wasm_driver_bt_send(KernelSmp m, int p0, long p1, int p2) => host.wasm_driver_bt_send(null!, p0, p1, p2);
    public int wasm_driver_bt_status(KernelSmp m) => host.wasm_driver_bt_status(null!);
    public long wasm_driver_camera_frame(KernelSmp m, long p0, long p1, long p2, long p3) => host.wasm_driver_camera_frame(null!, p0, p1, p2, p3);
    public long wasm_driver_camera_init(KernelSmp m) => host.wasm_driver_camera_init(null!);
    public void wasm_driver_camera_stream(KernelSmp m, int p0, int p1, int p2, int p3, int p4, int p5, int p6) => host.wasm_driver_camera_stream(null!, p0, p1, p2, p3, p4, p5, p6);
    public int wasm_driver_console_size(KernelSmp m) => host.wasm_driver_console_size(null!);
    public int wasm_driver_fb_attach(KernelSmp m, long p0, int p1, int p2, int p3, int p4) => host.wasm_driver_fb_attach(null!, p0, p1, p2, p3, p4);
    public long wasm_driver_fb_init(KernelSmp m) => host.wasm_driver_fb_init(null!);
    public int wasm_driver_fb_mode(KernelSmp m) => host.wasm_driver_fb_mode(null!);
    public long wasm_driver_input_init(KernelSmp m) => host.wasm_driver_input_init(null!);
    public long wasm_driver_input_read(KernelSmp m, long p0, long p1) => host.wasm_driver_input_read(null!, p0, p1);
    public void wasm_driver_input_state(KernelSmp m, int p0) => host.wasm_driver_input_state(null!, p0);
    public long wasm_driver_net_init(KernelSmp m, long p0) => host.wasm_driver_net_init(null!, p0);
    public long wasm_driver_net_recv(KernelSmp m, long p0, long p1) => host.wasm_driver_net_recv(null!, p0, p1);
    public long wasm_driver_net_rx_len(KernelSmp m) => host.wasm_driver_net_rx_len(null!);
    public long wasm_driver_net_send(KernelSmp m, long p0, long p1) => host.wasm_driver_net_send(null!, p0, p1);
    public void wasm_driver_serial_close(KernelSmp m, int p0) => host.wasm_driver_serial_close(null!, p0);
    public void wasm_driver_serial_config(KernelSmp m, int p0, int p1, int p2) => host.wasm_driver_serial_config(null!, p0, p1, p2);
    public int wasm_driver_serial_init(KernelSmp m) => host.wasm_driver_serial_init(null!);
    public int wasm_driver_serial_open(KernelSmp m, int p0) => host.wasm_driver_serial_open(null!, p0);
    public int wasm_driver_serial_read(KernelSmp m, int p0, long p1, int p2) => host.wasm_driver_serial_read(null!, p0, p1, p2);
    public void wasm_driver_serial_set_signals(KernelSmp m, int p0, int p1) => host.wasm_driver_serial_set_signals(null!, p0, p1);
    public int wasm_driver_serial_status(KernelSmp m, int p0) => host.wasm_driver_serial_status(null!, p0);
    public int wasm_driver_serial_write(KernelSmp m, int p0, long p1, int p2) => host.wasm_driver_serial_write(null!, p0, p1, p2);
    public void wasm_driver_shm_attach(KernelSmp m, int p0, int p1, int p2, long p3, long p4, int p5) => host.wasm_driver_shm_attach(null!, p0, p1, p2, p3, p4, p5);
    public void wasm_driver_shm_detach(KernelSmp m, int p0) => host.wasm_driver_shm_detach(null!, p0);
    public int wasm_driver_shm_init(KernelSmp m, int p0) => host.wasm_driver_shm_init(null!, p0);
    public void wasm_driver_shm_reply(KernelSmp m, int p0, int p1) => host.wasm_driver_shm_reply(null!, p0, p1);
    public int wasm_driver_shm_request(KernelSmp m, long p0, int p1) => host.wasm_driver_shm_request(null!, p0, p1);
    public void wasm_driver_sound_capture_event(KernelSmp m, int p0, int p1, int p2, int p3) => host.wasm_driver_sound_capture_event(null!, p0, p1, p2, p3);
    public void wasm_driver_sound_event(KernelSmp m, int p0, int p1, int p2, int p3) => host.wasm_driver_sound_event(null!, p0, p1, p2, p3);
    public long wasm_driver_sound_init(KernelSmp m) => host.wasm_driver_sound_init(null!);
    public long wasm_driver_sound_read(KernelSmp m, long p0, long p1) => host.wasm_driver_sound_read(null!, p0, p1);
    public long wasm_driver_sound_write(KernelSmp m, long p0, long p1) => host.wasm_driver_sound_write(null!, p0, p1);
    public void wasm_driver_usb_cancel(KernelSmp m, int p0) => host.wasm_driver_usb_cancel(null!, p0);
    public int wasm_driver_usb_changed(KernelSmp m) => host.wasm_driver_usb_changed(null!);
    public int wasm_driver_usb_init(KernelSmp m) => host.wasm_driver_usb_init(null!);
    public int wasm_driver_usb_port(KernelSmp m, int p0) => host.wasm_driver_usb_port(null!, p0);
    public int wasm_driver_usb_port_op(KernelSmp m, int p0, int p1) => host.wasm_driver_usb_port_op(null!, p0, p1);
    public int wasm_driver_usb_reap(KernelSmp m, long p0, int p1) => host.wasm_driver_usb_reap(null!, p0, p1);
    public int wasm_driver_usb_submit(KernelSmp m, long p0) => host.wasm_driver_usb_submit(null!, p0);
    public void wasm_driver_virtio_config(KernelSmp m, int p0, int p1, long p2, int p3, int p4) => host.wasm_driver_virtio_config(null!, p0, p1, p2, p3, p4);
    public long wasm_driver_virtio_features(KernelSmp m, int p0) => host.wasm_driver_virtio_features(null!, p0);
    public int wasm_driver_virtio_init(KernelSmp m, int p0) => host.wasm_driver_virtio_init(null!, p0);
    public int wasm_driver_virtio_interrupt(KernelSmp m, int p0) => host.wasm_driver_virtio_interrupt(null!, p0);
    public void wasm_driver_virtio_notify(KernelSmp m, int p0, int p1) => host.wasm_driver_virtio_notify(null!, p0, p1);
    public int wasm_driver_virtio_queue_max(KernelSmp m, int p0, int p1) => host.wasm_driver_virtio_queue_max(null!, p0, p1);
    public int wasm_driver_virtio_queue_set(KernelSmp m, int p0, int p1, int p2, long p3, long p4, long p5) => host.wasm_driver_virtio_queue_set(null!, p0, p1, p2, p3, p4, p5);
    public int wasm_driver_virtio_set_features(KernelSmp m, int p0, long p1) => host.wasm_driver_virtio_set_features(null!, p0, p1);
    public void wasm_driver_virtio_status(KernelSmp m, int p0, int p1) => host.wasm_driver_virtio_status(null!, p0, p1);
    public int wasm_driver_vsock_init(KernelSmp m, int p0, int p1) => host.wasm_driver_vsock_init(null!, p0, p1);
    public int wasm_driver_vsock_keep(KernelSmp m, int p0, int p1) => host.wasm_driver_vsock_keep(null!, p0, p1);
    public int wasm_driver_vsock_recv(KernelSmp m, long p0, int p1) => host.wasm_driver_vsock_recv(null!, p0, p1);
    public int wasm_driver_vsock_rx_len(KernelSmp m) => host.wasm_driver_vsock_rx_len(null!);
    public int wasm_driver_vsock_send(KernelSmp m, long p0, long p1, int p2) => host.wasm_driver_vsock_send(null!, p0, p1, p2);
    public void wasm_dump_stacktrace(KernelSmp m, long p0, long p1) => host.wasm_dump_stacktrace(null!, p0, p1);
    public int wasm_snapshot_point(KernelSmp m, int p0, long p1, long p2, long p3) => host.wasm_snapshot_point(null!, p0, p1, p2, p3);
}
