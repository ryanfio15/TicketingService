# Run on worker: imports the images from /tmp/images.tgz and offers them to the other servers for two minutes.
set -e; rm -rf /tmp/share.new; mkdir -p /tmp/share.new; tar -xzf /tmp/images.tgz -C /tmp/share.new; [ -f /tmp/share.new/images.tar ] || mv /tmp/share.new/*.tar /tmp/share.new/images.tar
rm -rf /tmp/share; mv /tmp/share.new /tmp/share; sudo k3s ctr images import /tmp/share/images.tar | wc -l
sudo systemctl stop imgshare 2>/dev/null || true; sudo systemctl reset-failed imgshare 2>/dev/null || true; sudo systemd-run -q --collect --unit=imgshare-$RANDOM --uid=ubuntu -p RuntimeMaxSec=120 python3 -m http.server 8999 --bind 192.168.50.15 --directory /tmp/share; for i in 1 2 3 4 5; do sleep 1; curl -fsI http://192.168.50.15:8999/images.tar | head -1 && exit 0; done; exit 1
