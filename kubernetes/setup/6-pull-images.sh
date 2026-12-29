# 6-pull-images.sh tag: run on the API servers within two minutes of 5-share-images.sh.
set -e; curl -fs http://192.168.50.15:8999/images.tar -o /tmp/images.tar; sudo k3s ctr images import /tmp/images.tar >/dev/null; rm /tmp/images.tar; sudo k3s ctr images ls -q | grep "ticketing-api:$1"
