# Joins a server to the cluster. Needs the token in /opt/ticketing/k3s.token (fabric/join_token.py puts it there).
# Uses /usr/local/bin/k3s if it was copied there already: downloads from GitHub were very slow at CERN.
set -e
V="v1.37.4+k3s1"
IP=$(ip -4 -br addr show enp7s0 | awk '{print $3}' | cut -d/ -f1)
[ -x /usr/local/bin/k3s ] && SKIP=true || SKIP=false
[ -f /tmp/k3s-install.sh ] || curl -sfL https://get.k3s.io -o /tmp/k3s-install.sh
sudo INSTALL_K3S_VERSION="$V" INSTALL_K3S_SKIP_DOWNLOAD=$SKIP K3S_TOKEN_FILE=/opt/ticketing/k3s.token sh /tmp/k3s-install.sh agent --server https://192.168.50.10:6443 --node-ip "$IP" --flannel-iface enp7s0 2>&1 | tail -1
sudo systemctl is-active k3s-agent
