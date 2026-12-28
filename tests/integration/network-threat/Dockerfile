FROM ubuntu:24.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq python3 nftables iproute2 conntrack iputils-ping ufw iptables >/dev/null && rm -rf /var/lib/apt/lists/*
