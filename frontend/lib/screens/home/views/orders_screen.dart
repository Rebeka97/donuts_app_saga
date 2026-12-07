import 'dart:async';
import 'dart:convert';

import 'package:donuts_app/components/max_width_content.dart';
import 'package:donuts_app/core/constants/app_colors.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/core/constants/app_fonts.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:flutter/material.dart';
import 'package:http/http.dart' as http;

class OrdersScreen extends StatefulWidget {
  final String baseUrl;
  final http.Client? client;

  const OrdersScreen({
    super.key,
    this.baseUrl = 'http://localhost:5101',
    this.client,
  });

  @override
  State<OrdersScreen> createState() => _OrdersScreenState();
}

class _OrdersScreenState extends State<OrdersScreen> {
  late final http.Client _client;
  late final bool _ownsClient;
  late Future<List<_SagaOrder>> _orders;
  late final Timer _refreshTimer;
  bool _isRefreshing = true;
  String _statusFilter = 'All';

  @override
  void initState() {
    super.initState();
    _ownsClient = widget.client == null;
    _client = widget.client ?? http.Client();
    _orders = _fetchAndCache();
    _refreshTimer = Timer.periodic(const Duration(seconds: 5), (_) {
      if (!_isRefreshing) _reload();
    });
  }

  @override
  void dispose() {
    _refreshTimer.cancel();
    if (_ownsClient) _client.close();
    super.dispose();
  }

  Future<List<_SagaOrder>> _fetchAndCache() async {
    try {
      return await _fetchOrders();
    } finally {
      _isRefreshing = false;
    }
  }

  Future<List<_SagaOrder>> _fetchOrders() async {
    final baseUrl = widget.baseUrl.replaceFirst(RegExp(r'/+$'), '');
    final response = await _client.get(Uri.parse('$baseUrl/orders'));

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw HttpException(
        'Order history request failed (HTTP ${response.statusCode}).',
      );
    }

    final decoded = jsonDecode(response.body);
    if (decoded is! List<dynamic>) {
      throw const FormatException('Expected an order list from the API.');
    }

    return decoded.map(_SagaOrder.fromJson).toList();
  }

  void _reload() {
    if (_isRefreshing) return;
    setState(() {
      _isRefreshing = true;
      _orders = _fetchAndCache();
    });
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      backgroundColor: Theme.of(context).colorScheme.surface,
      appBar: AppBar(
        title: const Text(
          'Order History',
          style: TextStyle(
            fontFamily: AppFonts.poiretOne,
            fontWeight: FontWeight.bold,
          ),
        ),
        actions: [
          IconButton(
            tooltip: 'Refresh orders',
            onPressed: _reload,
            icon: const Icon(Icons.refresh),
          ),
          PopupMenuButton<String>(
            tooltip: 'Operator view',
            initialValue: _statusFilter,
            onSelected: (filter) => setState(() => _statusFilter = filter),
            itemBuilder: (context) => const [
              PopupMenuItem(value: 'All', child: Text('All orders')),
              PopupMenuItem(
                value: 'NeedsAttention',
                child: Text('Needs attention'),
              ),
              PopupMenuItem(value: 'Inconsistent', child: Text('Inconsistent')),
            ],
            icon: const Icon(Icons.admin_panel_settings_outlined),
          ),
        ],
      ),
      body: FutureBuilder<List<_SagaOrder>>(
        future: _orders,
        builder: (context, snapshot) {
          if (snapshot.connectionState == ConnectionState.waiting &&
              !snapshot.hasData) {
            return const Center(child: CircularProgressIndicator());
          }

          if (snapshot.hasError) {
            return Center(
              child: Padding(
                padding: const EdgeInsets.all(AppDimens.pagePadding),
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    const Text(
                      'Could not load order history.',
                      textAlign: TextAlign.center,
                    ),
                    const SizedBox(height: AppDimens.spaceM),
                    Text(
                      '${snapshot.error}',
                      textAlign: TextAlign.center,
                      style: const TextStyle(color: AppColors.mutedText),
                    ),
                    const SizedBox(height: AppDimens.spaceM),
                    FilledButton(
                      onPressed: _reload,
                      child: const Text('Retry'),
                    ),
                  ],
                ),
              ),
            );
          }

          final allOrders = snapshot.data ?? const [];
          final orders = _statusFilter == 'All'
              ? allOrders
              : allOrders
                    .where((order) => order.status == _statusFilter)
                    .toList();
          if (orders.isEmpty) {
            return const Center(
              child: Text(
                'No matching orders.',
                style: TextStyle(color: AppColors.mutedText),
              ),
            );
          }

          return MaxWidthContent(
            child: ListView.separated(
              padding: const EdgeInsets.all(AppDimens.pagePadding),
              itemCount: orders.length,
              separatorBuilder: (_, _) =>
                  const SizedBox(height: AppDimens.spaceM),
              itemBuilder: (context, index) => _OrderCard(order: orders[index]),
            ),
          );
        },
      ),
    );
  }
}

class _OrderCard extends StatelessWidget {
  final _SagaOrder order;

  const _OrderCard({required this.order});

  @override
  Widget build(BuildContext context) {
    final statusDescription = switch (order.status) {
      'OrderCreated' => 'Processing has started; payment is not confirmed.',
      'InventoryReserved' ||
      'PaymentCompleted' ||
      'InventoryReleased' => 'Processing is not complete.',
      'Cancelled' => 'Order failed or was cancelled.',
      'NeedsAttention' =>
        'Order requires operator attention; it is not complete.',
      'Inconsistent' =>
        'Order has a conflicting state and requires investigation.',
      _ => null,
    };
    final statusColor = switch (order.status) {
      'Completed' => Colors.green.shade700,
      'Cancelled' || 'Inconsistent' => Colors.red.shade700,
      'NeedsAttention' => Colors.deepOrange.shade700,
      _ => AppColors.blue,
    };

    return Card(
      color: AppColors.cardBackground,
      clipBehavior: Clip.antiAlias,
      child: ExpansionTile(
        title: Text(
          order.orderId,
          style: const TextStyle(fontWeight: FontWeight.w600),
        ),
        subtitle: Padding(
          padding: const EdgeInsets.only(top: AppDimens.spaceXs),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                '${AppStrings.price(order.totalAmount)} · ${order.createdAtLabel}',
              ),
              if (statusDescription != null)
                Text(
                  statusDescription,
                  style: const TextStyle(
                    fontSize: 12,
                    color: AppColors.mutedText,
                  ),
                ),
              if (order.items.isNotEmpty)
                Text(
                  order.items
                      .map((item) => '${item.quantity}x ${item.name}')
                      .join(', '),
                  maxLines: 2,
                  overflow: TextOverflow.ellipsis,
                  style: const TextStyle(
                    fontSize: 12,
                    color: AppColors.mutedText,
                  ),
                ),
            ],
          ),
        ),
        trailing: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            _StatusChip(label: order.status, color: statusColor),
            const Icon(Icons.expand_more),
          ],
        ),
        childrenPadding: const EdgeInsets.fromLTRB(
          AppDimens.pagePadding,
          0,
          AppDimens.pagePadding,
          AppDimens.pagePadding,
        ),
        children: [
          if (order.failureReason != null)
            _OrderInfo(
              label: 'Failure reason',
              value: order.failureReason!,
              color: Colors.red.shade700,
            ),
          if (order.items.isNotEmpty) ...[
            _OrderInfo(label: 'Items', value: '${order.items.length}'),
            for (final item in order.items)
              ListTile(
                dense: true,
                contentPadding: EdgeInsets.zero,
                title: Text(item.name),
                trailing: Text(
                  '${item.quantity}x ${AppStrings.price(item.unitPrice)}',
                ),
              ),
          ],
          if (order.auditTrail.isNotEmpty) ...[
            const Align(
              alignment: Alignment.centerLeft,
              child: Padding(
                padding: EdgeInsets.only(
                  top: AppDimens.spaceS,
                  bottom: AppDimens.spaceXs,
                ),
                child: Text(
                  'Saga audit trail',
                  style: TextStyle(fontWeight: FontWeight.bold),
                ),
              ),
            ),
            for (final entry in order.auditTrail)
              ListTile(
                dense: true,
                contentPadding: EdgeInsets.zero,
                leading: const Icon(Icons.circle, size: 10),
                title: Text(entry.eventType),
                subtitle: Text('${entry.details}\n${entry.occurredAtLabel}'),
              ),
          ],
        ],
      ),
    );
  }
}

class _StatusChip extends StatelessWidget {
  final String label;
  final Color color;

  const _StatusChip({required this.label, required this.color});

  @override
  Widget build(BuildContext context) {
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 6),
      decoration: BoxDecoration(
        color: color.withValues(alpha: 0.12),
        borderRadius: BorderRadius.circular(AppDimens.radiusPill),
      ),
      child: Text(
        label,
        style: TextStyle(
          color: color,
          fontWeight: FontWeight.bold,
          fontSize: 12,
        ),
      ),
    );
  }
}

class _OrderInfo extends StatelessWidget {
  final String label;
  final String value;
  final Color? color;

  const _OrderInfo({required this.label, required this.value, this.color});

  @override
  Widget build(BuildContext context) {
    return Padding(
      padding: const EdgeInsets.only(top: AppDimens.spaceS),
      child: Align(
        alignment: Alignment.centerLeft,
        child: Text(
          '$label: $value',
          style: TextStyle(color: color ?? AppColors.mutedText),
        ),
      ),
    );
  }
}

class _SagaOrder {
  static const _stateNames = [
    'OrderCreated',
    'InventoryReserved',
    'PaymentCompleted',
    'Completed',
    'InventoryReleased',
    'Cancelled',
    'NeedsAttention',
    'Inconsistent',
  ];

  final String orderId;
  final double totalAmount;
  final String status;
  final String? failureReason;
  final DateTime createdAt;
  final List<_SagaOrderItem> items;
  final List<_SagaAuditEntry> auditTrail;

  const _SagaOrder({
    required this.orderId,
    required this.totalAmount,
    required this.status,
    required this.failureReason,
    required this.createdAt,
    required this.items,
    required this.auditTrail,
  });

  String get createdAtLabel => _formatDate(createdAt);

  factory _SagaOrder.fromJson(Object? value) {
    if (value is! Map<String, dynamic>) {
      throw const FormatException('Each order must be a JSON object.');
    }

    final orderId = value['orderId'];
    final amount = value['totalAmount'];
    final createdAtValue = value['createdAt'];
    final itemsValue = value['items'];
    final auditValue = value['auditTrail'];

    if (orderId is! String || amount is! num || createdAtValue is! String) {
      throw const FormatException('Order is missing required fields.');
    }
    if (itemsValue != null && itemsValue is! List<dynamic>) {
      throw const FormatException('Order items must be a JSON list.');
    }
    if (auditValue != null && auditValue is! List<dynamic>) {
      throw const FormatException('Order audit trail must be a JSON list.');
    }

    final createdAt = DateTime.tryParse(createdAtValue);
    if (createdAt == null) {
      throw const FormatException('Order createdAt must be a valid date.');
    }

    return _SagaOrder(
      orderId: orderId,
      totalAmount: amount.toDouble(),
      status: _parseStatus(value['state']),
      failureReason: value['failureReason'] as String?,
      createdAt: createdAt,
      items: (itemsValue as List<dynamic>? ?? const [])
          .map(_SagaOrderItem.fromJson)
          .toList(),
      auditTrail: (auditValue as List<dynamic>? ?? const [])
          .map(_SagaAuditEntry.fromJson)
          .toList(),
    );
  }

  static String _parseStatus(Object? value) {
    if (value is int && value >= 0 && value < _stateNames.length) {
      return _stateNames[value];
    }
    if (value is String) {
      return _stateNames.cast<String?>().firstWhere(
            (state) => state?.toLowerCase() == value.toLowerCase(),
            orElse: () => value,
          ) ??
          value;
    }
    return 'Unknown';
  }
}

class _SagaOrderItem {
  final String name;
  final int quantity;
  final double unitPrice;

  const _SagaOrderItem({
    required this.name,
    required this.quantity,
    required this.unitPrice,
  });

  factory _SagaOrderItem.fromJson(Object? value) {
    if (value is! Map<String, dynamic>) {
      throw const FormatException('Each order item must be a JSON object.');
    }

    final name = value['name'];
    final quantity = value['quantity'];
    final unitPrice = value['unitPrice'];
    if (name is! String || quantity is! int || unitPrice is! num) {
      throw const FormatException('Order item is missing required fields.');
    }

    return _SagaOrderItem(
      name: name,
      quantity: quantity,
      unitPrice: unitPrice.toDouble(),
    );
  }
}

class _SagaAuditEntry {
  final String eventType;
  final String details;
  final DateTime occurredAt;

  const _SagaAuditEntry({
    required this.eventType,
    required this.details,
    required this.occurredAt,
  });

  String get occurredAtLabel => _formatDate(occurredAt);

  factory _SagaAuditEntry.fromJson(Object? value) {
    if (value is! Map<String, dynamic>) {
      throw const FormatException('Each audit entry must be a JSON object.');
    }

    final eventType = value['eventType'];
    final details = value['details'];
    final occurredAtValue = value['occurredAt'];
    if (eventType is! String ||
        details is! String ||
        occurredAtValue is! String) {
      throw const FormatException('Audit entry is missing required fields.');
    }

    final occurredAt = DateTime.tryParse(occurredAtValue);
    if (occurredAt == null) {
      throw const FormatException('Audit occurredAt must be a valid date.');
    }

    return _SagaAuditEntry(
      eventType: eventType,
      details: details,
      occurredAt: occurredAt,
    );
  }
}

String _formatDate(DateTime value) {
  final local = value.toLocal();
  String twoDigits(int number) => number.toString().padLeft(2, '0');
  return '${local.year}-${twoDigits(local.month)}-${twoDigits(local.day)} '
      '${twoDigits(local.hour)}:${twoDigits(local.minute)}';
}

class HttpException implements Exception {
  final String message;

  const HttpException(this.message);

  @override
  String toString() => message;
}
