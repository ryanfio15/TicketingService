# Private network, names, and a firewall on the management interface. Safe to repeat.
set -e
declare -A IP=([lb]=10 [api1]=11 [api2]=12 [api3]=13 [api4]=14 [worker]=15 [sql1]=21 [sql2]=22 [sql3]=23 [sql4]=24 [load1]=31 [load2]=32)
H=$(hostname); H=${H%%.*}; [ -n "${IP[$H]}" ] || { echo "unexpected hostname $H"; exit 1; }
M=$(ip -6 route show default | awk '{print $5}' | head -1); P=$(ls /sys/class/net | grep -E '^en' | grep -v "^$M$" | head -1)
MAC=$(cat /sys/class/net/$P/address)
sudo tee /etc/netplan/60-private.yaml >/dev/null <<N
network:
  version: 2
  ethernets:
    $P:
      match: {macaddress: "$MAC"}
      dhcp4: false
      dhcp6: false
      addresses: [192.168.50.${IP[$H]}/24]
N
sudo chmod 600 /etc/netplan/60-private.yaml; sudo netplan apply 2>/dev/null || true
grep -q ticketing.internal /etc/hosts || echo "192.168.50.10 api.ticketing.internal auth.ticketing.internal" | sudo tee -a /etc/hosts >/dev/null
# Ubuntu's daily updates kept the disks busy for half an hour and ruined a measurement. These servers live for
# days and only SSH is open; a server that stays should keep its updates.
sudo systemctl disable -q --now apt-daily.timer apt-daily-upgrade.timer man-db.timer
sudo mkdir -p /opt/ticketing; sudo chown ubuntu:ubuntu /opt/ticketing; chmod 700 /opt/ticketing
# Only SSH from outside: Kubernetes opens ports on every interface.
sudo tee /etc/systemd/system/mgmt-firewall.service >/dev/null <<N
[Unit]
After=network-online.target
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/sh -c 'for t in ip6tables iptables; do \$t -N MGMT 2>/dev/null || \$t -F MGMT; \$t -C INPUT -i $M -j MGMT 2>/dev/null || \$t -I INPUT -i $M -j MGMT; \$t -A MGMT -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN; \$t -A MGMT -p tcp --dport 22 -j RETURN; done; ip6tables -A MGMT -p ipv6-icmp -j RETURN; iptables -A MGMT -p icmp -j RETURN; ip6tables -A MGMT -p udp --dport 546 -j RETURN; iptables -A MGMT -p udp --dport 68 -j RETURN; ip6tables -A MGMT -j DROP; iptables -A MGMT -j DROP'
[Install]
WantedBy=multi-user.target
N
sudo systemctl daemon-reload; sudo systemctl enable -q mgmt-firewall; sudo systemctl restart mgmt-firewall
sleep 3; echo "$H mgmt=$M private=$(ip -br addr show $P) ntp=$(timedatectl show -p NTPSynchronized --value) mtu=$(cat /sys/class/net/$P/mtu)"; ping -c1 -W2 192.168.50.10 >/dev/null && echo "lb reachable"
