#!/bin/bash
# Installs Windows and waits until its tests are done. A machine whose picture stands still before it has said anything is started anew.
ask() { echo "$1" | sudo socat - UNIX-CONNECT:mon >/dev/null 2>&1; }
start() {
  sudo rm -f mon disk.qcow2; cp /usr/share/OVMF/OVMF_VARS_4M.fd vars.fd; qemu-img create -q -f qcow2 disk.qcow2 90G
  sudo qemu-system-x86_64 -enable-kvm -machine q35 -cpu host,hv_relaxed,hv_vapic,hv_spinlocks=0x1fff,hv_time -smp 4 -m 11G \
    -drive if=pflash,format=raw,readonly=on,file=/usr/share/OVMF/OVMF_CODE_4M.fd -drive if=pflash,format=raw,file=vars.fd \
    -drive id=d,if=none,file=disk.qcow2,cache=unsafe,discard=unmap -device nvme,drive=d,serial=1,bootindex=1 \
    -drive id=c,if=none,media=cdrom,readonly=on,file=win.iso -device ide-cd,drive=c,bus=ide.0,bootindex=2 \
    -drive id=s,if=none,media=cdrom,readonly=on,file=setup.iso -device ide-cd,drive=s,bus=ide.1 \
    -netdev user,id=n -device e1000e,netdev=n -vga std -display none -usb -device usb-tablet \
    -monitor unix:mon,server,nowait -pidfile qemu.pid -daemonize
  for i in $(seq 1 12); do ask "sendkey ret"; sleep 1; done # "Press any key to boot from CD"
}
start; same=0; before=; tries=1
for i in $(seq 1 130); do
  [ -e /tmp/done ] && break
  ask "screendump $PWD/s.ppm"; sleep 1; now=$(sudo md5sum s.ppm | cut -d' ' -f1)
  [ $((i % 3)) = 1 ] && sudo convert s.ppm -resize 50% "shots/$(printf %03d $i).png" 2>/dev/null
  if [ "$now" = "$before" ]; then same=$((same + 1)); else same=0; fi; before=$now
  if [ ! -s host.log ] && [ $same -ge 5 ] && [ $tries -lt 4 ]; then
    echo "minute $i: the picture stands still, starting anew"; sudo kill "$(sudo cat qemu.pid)"; sleep 3; tries=$((tries + 1)); same=0; start
  fi
  sleep 57
done
cat host.log; df -h / | tail -1
