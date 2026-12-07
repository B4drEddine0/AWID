#!/usr/bin/env python3
"""Picks one list price from an Azure Retail Prices API answer (https://prices.azure.com/api/retail/prices) read on stdin.

Usage: price.py <kind>
  vm        a Linux, pay-as-you-go hourly price (not Windows, Spot or Low Priority)        -> monthly = hourly x 730
  ip        a Standard static public IPv4, hourly                                           -> monthly = hourly x 730
  acr       the Basic registry unit, daily                                                  -> monthly = daily x 30.4
  disk      a managed disk tier, monthly (the filter already names the tier)                -> monthly
Prints "<monthly USD>" rounded to 2 decimals, or nothing (exit 1) when no item matches. Only the public price list is read;
nothing about the user's account. Prices are list prices before taxes, credits, reservations and discounts.
"""
import json
import sys

HOURS_PER_MONTH = 730
DAYS_PER_MONTH = 30.4


def pick(kind, items):
    for item in items:
        if item.get("type") != "Consumption":
            continue
        product = item.get("productName", "")
        sku = item.get("skuName", "")
        meter = item.get("meterName", "")
        unit = item.get("unitOfMeasure", "")
        price = float(item.get("retailPrice", 0))
        if kind == "vm":
            if "Windows" in product or "Spot" in sku or "Low Priority" in sku or unit != "1 Hour":
                continue
            return price * HOURS_PER_MONTH
        if kind == "ip":
            if "Standard IPv4 Static Public IP" in meter and unit == "1 Hour":
                return price * HOURS_PER_MONTH
            continue
        if kind == "acr":
            if sku == "Basic" and "Registry Unit" in meter and unit == "1/Day":
                return price * DAYS_PER_MONTH
            continue
        if kind == "disk":
            if "Disk" in meter and unit == "1/Month":
                return price
            continue
    return None


def main():
    if len(sys.argv) != 2 or sys.argv[1] not in ("vm", "ip", "acr", "disk"):
        print(__doc__, file=sys.stderr)
        return 2
    try:
        data = json.load(sys.stdin)
    except (ValueError, OSError):
        return 1
    value = pick(sys.argv[1], data.get("Items", []))
    if value is None:
        return 1
    print(f"{value:.2f}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
