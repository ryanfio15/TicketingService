# Installs Kubernetes (k3s) on lb and makes the join token.
set -e; umask 077; [ -f /opt/ticketing/k3s.token ] || openssl rand -hex 32 > /opt/ticketing/k3s.token; umask 022
curl -sfL https://get.k3s.io -o /tmp/k3s-install.sh
V="v1.37.4+k3s1"
sudo INSTALL_K3S_VERSION="$V" K3S_TOKEN_FILE=/opt/ticketing/k3s.token sh /tmp/k3s-install.sh server --node-ip 192.168.50.10 --advertise-address 192.168.50.10 --flannel-iface enp7s0 --disable servicelb --write-kubeconfig-mode 600 2>&1 | tail -2
for i in $(seq 30); do sudo k3s kubectl get node lb 2>/dev/null | grep -q ' Ready' && break; sleep 2; done; sudo k3s kubectl get nodes
