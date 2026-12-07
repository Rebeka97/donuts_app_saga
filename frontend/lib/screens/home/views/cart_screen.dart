import 'dart:async';
import 'dart:convert';

import 'package:donuts_app/components/donut/donut_picture.dart';
import 'package:donuts_app/components/max_width_content.dart';
import 'package:donuts_app/components/primary_button.dart';
import 'package:donuts_app/core/constants/app_colors.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/core/constants/app_fonts.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:donuts_app/screens/home/blocs/cart/cart.dart';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:http/http.dart' as http;

enum _OrderResult {
  rejected,
  unknownSubmission,
  pending,
  confirmed,
  cancelled,
  attention,
  inconsistent,
}

class CartScreen extends StatefulWidget {
  final Future<void> Function(CartState state)? onCheckout;
  final String orderServiceBaseUrl;
  final http.Client? httpClient;

  const CartScreen({
    super.key,
    this.onCheckout,
    this.orderServiceBaseUrl = 'http://localhost:5101',
    this.httpClient,
  });

  @override
  State<CartScreen> createState() => _CartScreenState();
}

class _CartScreenState extends State<CartScreen> {
  bool _isSubmitting = false;
  bool _isWaitingForOrder = false;
  String? _paymentSimulation;
  late final http.Client _httpClient;

  @override
  void initState() {
    super.initState();
    _httpClient = widget.httpClient ?? http.Client();
  }

  @override
  void dispose() {
    if (widget.httpClient == null) _httpClient.close();
    super.dispose();
  }

  static const _simulationLabels = {
    'transient': 'Temporary payment failure',
    'permanent': 'Permanent payment failure',
    'unknown': 'Unknown payment outcome',
  };

  Future<void> _selectPaymentSimulation() async {
    final selected = await showDialog<String>(
      context: context,
      builder: (context) => SimpleDialog(
        title: const Text('Simulate payment failure'),
        children: [
          const Padding(
            padding: EdgeInsets.symmetric(horizontal: 24),
            child: Text(
              'Demo only. A real order is created; follow its status in Order History.',
            ),
          ),
          SimpleDialogOption(
            onPressed: () => Navigator.pop(context, 'none'),
            child: const Text('No simulation'),
          ),
          for (final entry in _simulationLabels.entries)
            SimpleDialogOption(
              onPressed: () => Navigator.pop(context, entry.key),
              child: Text(entry.value),
            ),
        ],
      ),
    );
    if (!mounted || selected == null) return;
    setState(() => _paymentSimulation = selected == 'none' ? null : selected);
  }

  Future<void> _submitOrder(BuildContext context, CartState state) async {
    if (_isSubmitting || state.items.isEmpty) return;
    if (state.hasStockIssues) {
      await _showOrderResult(
        context,
        result: _OrderResult.rejected,
        message: 'One or more quantities exceed the available stock.',
      );
      return;
    }

    setState(() => _isSubmitting = true);

    final cartCubit = context.read<CartCubit>();
    var accepted = false;

    try {
      if (widget.onCheckout != null) {
        await widget.onCheckout!(state);
        if (!context.mounted) return;
        cartCubit.clear();
        await _showOrderResult(
          context,
          result: _OrderResult.confirmed,
          message: 'Your order has been placed successfully.',
        );
      } else {
        final payload = {
          'totalAmount': state.totalPrice,
          if (_paymentSimulation != null)
            'paymentSimulation': _paymentSimulation,
          'items': state.items
              .map(
                (item) => {
                  'donutId': item.donut.donutId,
                  'name': item.donut.name,
                  'quantity': item.quantity,
                  'unitPrice': item.effectiveUnitPrice,
                },
              )
              .toList(),
        };

        final endpoint = _paymentSimulation == null
            ? '/orders'
            : '/orders/simulate-payment';
        final uri = Uri.parse(
          '${widget.orderServiceBaseUrl.replaceAll(RegExp(r'/+$'), '')}$endpoint',
        );

        final response = await _httpClient.post(
          uri,
          headers: {'Content-Type': 'application/json'},
          body: jsonEncode(payload),
        );

        if (!context.mounted) return;

        if (response.statusCode < 200 || response.statusCode >= 300) {
          var message =
              'The server could not accept your order (HTTP ${response.statusCode}). ${response.body}';
          if (_paymentSimulation != null && response.statusCode == 400) {
            try {
              final error = jsonDecode(response.body);
              if (error is Map<String, dynamic> &&
                  error['error'] ==
                      'Payment simulation is disabled on this server.') {
                message =
                    'Payment simulation is disabled. Start OrderService with '
                    'Demo__EnablePaymentSimulation=true, then place the order again. '
                    'See the backend README for instructions.';
              }
            } on FormatException catch (error) {
              debugPrint('Could not parse order error response: $error');
            }
          }
          await _showOrderResult(
            context,
            result: _OrderResult.rejected,
            message: message,
          );
          return;
        }

        accepted = true;
        String? orderId;
        try {
          final decoded = jsonDecode(response.body);
          if (decoded is Map<String, dynamic> &&
              decoded['orderId'] is String &&
              (decoded['orderId'] as String).isNotEmpty) {
            orderId = decoded['orderId'] as String;
          } else {
            debugPrint('Accepted order response did not contain an order ID.');
          }
        } on FormatException catch (error) {
          debugPrint('Could not parse order response: $error');
        }

        setState(() => _isWaitingForOrder = true);
        cartCubit.clear();
        final outcome = orderId == null
            ? (
                result: _OrderResult.pending,
                message:
                    'The order was accepted, but its ID was unavailable. '
                    'Check Order History before placing another order.',
              )
            : await _waitForOrder(orderId);
        if (!context.mounted) return;
        setState(() => _isWaitingForOrder = false);
        await _showOrderResult(
          context,
          result: outcome.result,
          message: outcome.message,
        );
      }
    } catch (e) {
      if (!context.mounted) return;
      debugPrint('Order submission or status check failed: $e');
      if (accepted) setState(() => _isWaitingForOrder = false);
      await _showOrderResult(
        context,
        result: accepted
            ? _OrderResult.pending
            : widget.onCheckout == null
            ? _OrderResult.unknownSubmission
            : _OrderResult.rejected,
        message: accepted
            ? 'The order was accepted, but its status could not be checked. '
                  'Follow it in Order History.'
            : widget.onCheckout != null
            ? 'We could not place your order. $e'
            : 'We could not confirm whether your order was received. '
                  'Check Order History before trying again. $e',
      );
    } finally {
      if (mounted) {
        setState(() => _isSubmitting = false);
      }
    }
  }

  Future<({_OrderResult result, String message})> _waitForOrder(
    String orderId,
  ) async {
    final pendingMessage =
        'Your order (#$orderId) is still being processed. '
        'Payment has not been confirmed. Follow its status in Order History.';
    var tracking = true;

    Future<({_OrderResult result, String message})> poll() async {
      final baseUrl = widget.orderServiceBaseUrl.replaceAll(RegExp(r'/+$'), '');
      final uri = Uri.parse('$baseUrl/orders/${Uri.encodeComponent(orderId)}');
      while (tracking && mounted) {
        final response = await _httpClient.get(uri);
        if (!tracking || !mounted) break;
        if (response.statusCode != 200) {
          debugPrint(
            'Order status request failed: HTTP ${response.statusCode}.',
          );
          return (
            result: _OrderResult.pending,
            message:
                'Could not check the status of order #$orderId '
                '(HTTP ${response.statusCode}). Follow it in Order History.',
          );
        }

        final body = jsonDecode(response.body);
        if (body is! Map<String, dynamic> ||
            (body['state'] is! int && body['state'] is! String)) {
          throw const FormatException('Order status response is invalid.');
        }
        final status = body['state'];
        final reason = body['failureReason'];
        final failureDetail = reason is String && reason.isNotEmpty
            ? '\n\n$reason'
            : '';
        switch (status) {
          case 3 || 'Completed':
            return (
              result: _OrderResult.confirmed,
              message: 'Your order (#$orderId) and payment were successful.',
            );
          case 5 || 'Cancelled':
            return (
              result: _OrderResult.cancelled,
              message:
                  'Order #$orderId was cancelled.$failureDetail '
                  'See Order History for details.',
            );
          case 6 || 'NeedsAttention':
            return (
              result: _OrderResult.attention,
              message:
                  'Order #$orderId requires review and is not complete.'
                  '$failureDetail See Order History for details.',
            );
          case 7 || 'Inconsistent':
            return (
              result: _OrderResult.inconsistent,
              message:
                  'Order #$orderId has a conflicting status and requires '
                  'review. See Order History for details.',
            );
        }
        await Future<void>.delayed(const Duration(seconds: 1));
      }
      return (result: _OrderResult.pending, message: pendingMessage);
    }

    try {
      return await poll().timeout(const Duration(seconds: 15));
    } on TimeoutException {
      return (result: _OrderResult.pending, message: pendingMessage);
    } on http.ClientException catch (error) {
      debugPrint('Could not check order #$orderId: $error');
      return (
        result: _OrderResult.pending,
        message:
            'Could not check the status of order #$orderId. '
            'Follow it in Order History.',
      );
    } on FormatException catch (error) {
      debugPrint('Could not parse order #$orderId status: $error');
      return (
        result: _OrderResult.pending,
        message:
            'Could not read the status of order #$orderId. '
            'Follow it in Order History.',
      );
    } finally {
      tracking = false;
    }
  }

  Future<void> _showOrderResult(
    BuildContext context, {
    required _OrderResult result,
    required String message,
  }) {
    final pending = result == _OrderResult.pending;
    final succeeded = result == _OrderResult.confirmed;
    final rejected =
        result == _OrderResult.rejected ||
        result == _OrderResult.unknownSubmission;
    final color = pending
        ? AppColors.blue
        : succeeded
        ? AppColors.pink
        : Theme.of(context).colorScheme.error;

    return showDialog<void>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        icon: Icon(
          pending
              ? Icons.schedule
              : succeeded
              ? Icons.check_circle_outline
              : Icons.error_outline,
          color: color,
          size: 52,
        ),
        title: Text(switch (result) {
          _OrderResult.pending => 'Order processing',
          _OrderResult.confirmed => 'Order confirmed',
          _OrderResult.rejected => 'Order not placed',
          _OrderResult.unknownSubmission => 'Order status unknown',
          _OrderResult.cancelled => 'Order cancelled',
          _OrderResult.attention => 'Order requires review',
          _OrderResult.inconsistent => 'Order requires review',
        }),
        content: Text(
          rejected ? '$message\n\nYour cart is unchanged.' : message,
          textAlign: TextAlign.center,
        ),
        actionsAlignment: MainAxisAlignment.center,
        actions: [
          TextButton(
            onPressed: () {
              Navigator.of(dialogContext).pop();
              if (!rejected && Navigator.of(context).canPop()) {
                Navigator.of(context).pop();
              }
            },
            child: Text(rejected ? 'Back to cart' : 'Continue shopping'),
          ),
        ],
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final surface = Theme.of(context).colorScheme.surface;

    return Scaffold(
      backgroundColor: surface,
      appBar: AppBar(
        backgroundColor: surface,
        title: const Text(
          'Cart',
          style: TextStyle(
            fontFamily: AppFonts.poiretOne,
            fontWeight: FontWeight.bold,
            fontSize: 26,
          ),
        ),
      ),
      body: BlocBuilder<CartCubit, CartState>(
        builder: (context, state) {
          if (_isWaitingForOrder) {
            return const Center(
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  CircularProgressIndicator(),
                  SizedBox(height: AppDimens.spaceM),
                  Text('Processing your order...'),
                ],
              ),
            );
          }
          if (state.items.isEmpty) {
            return const Center(
              child: Text(
                'Your cart is empty.',
                style: TextStyle(fontSize: 16, color: AppColors.mutedText),
              ),
            );
          }

          return Column(
            children: [
              Expanded(
                child: MaxWidthContent(
                  child: ListView.separated(
                    padding: const EdgeInsets.all(AppDimens.pagePadding),
                    itemCount: state.items.length,
                    separatorBuilder: (_, _) =>
                        const SizedBox(height: AppDimens.spaceM),
                    itemBuilder: (context, index) {
                      final item = state.items[index];
                      return Container(
                        padding: const EdgeInsets.all(AppDimens.spaceM),
                        decoration: BoxDecoration(
                          color: AppColors.cardBackground,
                          borderRadius: BorderRadius.circular(
                            AppDimens.radiusCard,
                          ),
                        ),
                        child: Row(
                          children: [
                            SizedBox(
                              width: 64,
                              height: 64,
                              child: ClipRRect(
                                borderRadius: BorderRadius.circular(12),
                                child: DonutPicture(
                                  picture: item.donut.picture,
                                ),
                              ),
                            ),
                            const SizedBox(width: AppDimens.spaceM),
                            Expanded(
                              child: Column(
                                crossAxisAlignment: CrossAxisAlignment.start,
                                children: [
                                  Text(
                                    item.donut.name,
                                    style: const TextStyle(
                                      fontFamily: AppFonts.poiretOne,
                                      fontWeight: FontWeight.bold,
                                      fontSize: 18,
                                    ),
                                  ),
                                  const SizedBox(height: 4),
                                  Text(
                                    AppStrings.price(item.subtotal),
                                    style: const TextStyle(
                                      fontWeight: FontWeight.bold,
                                      color: AppColors.pink,
                                    ),
                                  ),
                                ],
                              ),
                            ),
                            IconButton(
                              tooltip: 'Decrease quantity',
                              icon: const Icon(CupertinoIcons.minus_circle),
                              visualDensity: VisualDensity.compact,
                              constraints: const BoxConstraints.tightFor(
                                width: 36,
                                height: 36,
                              ),
                              padding: EdgeInsets.zero,
                              onPressed: _isSubmitting
                                  ? null
                                  : () => context
                                        .read<CartCubit>()
                                        .updateQuantity(
                                          item.donut.donutId,
                                          item.quantity - 1,
                                        ),
                            ),
                            _CartQuantityField(
                              donutId: item.donut.donutId,
                              quantity: item.quantity,
                              availableQuantity: item.donut.availableQuantity,
                              onSubmitted: (quantity) => context
                                  .read<CartCubit>()
                                  .updateQuantity(item.donut.donutId, quantity),
                            ),
                            IconButton(
                              tooltip: 'Increase quantity',
                              icon: const Icon(CupertinoIcons.plus_circle),
                              visualDensity: VisualDensity.compact,
                              constraints: const BoxConstraints.tightFor(
                                width: 36,
                                height: 36,
                              ),
                              padding: EdgeInsets.zero,
                              onPressed:
                                  _isSubmitting ||
                                      item.quantity >=
                                          item.donut.availableQuantity
                                  ? null
                                  : () => context
                                        .read<CartCubit>()
                                        .updateQuantity(
                                          item.donut.donutId,
                                          item.quantity + 1,
                                        ),
                            ),
                            IconButton(
                              tooltip: 'Remove item',
                              icon: const Icon(
                                CupertinoIcons.delete,
                                color: AppColors.pink,
                              ),
                              visualDensity: VisualDensity.compact,
                              constraints: const BoxConstraints.tightFor(
                                width: 36,
                                height: 36,
                              ),
                              padding: EdgeInsets.zero,
                              onPressed: _isSubmitting
                                  ? null
                                  : () => context.read<CartCubit>().removeDonut(
                                      item.donut.donutId,
                                    ),
                            ),
                          ],
                        ),
                      );
                    },
                  ),
                ),
              ),
              Container(
                key: const ValueKey('cart-summary-footer'),
                width: double.infinity,
                decoration: const BoxDecoration(
                  color: AppColors.cardBackground,
                ),
                child: MaxWidthContent(
                  child: Padding(
                    padding: const EdgeInsets.all(AppDimens.pagePadding),
                    child: Column(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Row(
                          mainAxisAlignment: MainAxisAlignment.spaceBetween,
                          children: [
                            const Text(
                              'Total',
                              style: TextStyle(
                                fontSize: 18,
                                fontWeight: FontWeight.bold,
                              ),
                            ),
                            Text(
                              AppStrings.price(state.totalPrice),
                              style: const TextStyle(
                                fontSize: 22,
                                fontWeight: FontWeight.bold,
                                color: AppColors.pink,
                              ),
                            ),
                          ],
                        ),
                        if (state.hasStockIssues) ...[
                          const SizedBox(height: AppDimens.spaceS),
                          Text(
                            'Some items exceed current stock. Update or remove them to continue.',
                            style: TextStyle(
                              color: Theme.of(context).colorScheme.error,
                              fontSize: 13,
                            ),
                            textAlign: TextAlign.center,
                          ),
                        ],
                        if (widget.onCheckout == null) ...[
                          TextButton.icon(
                            onPressed: _isSubmitting
                                ? null
                                : _selectPaymentSimulation,
                            icon: const Icon(Icons.science_outlined),
                            label: Text(
                              _paymentSimulation == null
                                  ? 'Simulate payment failure'
                                  : 'Simulation: ${_simulationLabels[_paymentSimulation]}',
                            ),
                          ),
                        ],
                        const SizedBox(height: AppDimens.spaceM),
                        SizedBox(
                          width: double.infinity,
                          height: AppDimens.detailsButtonHeight,
                          child: PrimaryButton(
                            label: _isSubmitting
                                ? 'Placing Order...'
                                : 'Place Order',
                            onPressed: _isSubmitting || state.hasStockIssues
                                ? null
                                : () => _submitOrder(context, state),
                            radius: AppDimens.radiusButton,
                            fontSize: 20,
                            backgroundColor: AppColors.pink,
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
              ),
            ],
          );
        },
      ),
    );
  }
}

class _CartQuantityField extends StatefulWidget {
  final String donutId;
  final int quantity;
  final int availableQuantity;
  final bool Function(int quantity) onSubmitted;

  const _CartQuantityField({
    required this.donutId,
    required this.quantity,
    required this.availableQuantity,
    required this.onSubmitted,
  });

  @override
  State<_CartQuantityField> createState() => _CartQuantityFieldState();
}

class _CartQuantityFieldState extends State<_CartQuantityField> {
  late final TextEditingController _controller;
  late final FocusNode _focusNode;
  String? _error;

  @override
  void initState() {
    super.initState();
    _controller = TextEditingController(text: '${widget.quantity}');
    _focusNode = FocusNode();
  }

  @override
  void didUpdateWidget(covariant _CartQuantityField oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.quantity != widget.quantity && !_focusNode.hasFocus) {
      _controller.text = '${widget.quantity}';
    }
    if (widget.quantity <= widget.availableQuantity) {
      _error = null;
    }
  }

  @override
  void dispose() {
    _controller.dispose();
    _focusNode.dispose();
    super.dispose();
  }

  void _submit(String value) {
    final quantity = int.tryParse(value);
    if (quantity == null ||
        quantity < 1 ||
        quantity > widget.availableQuantity) {
      setState(() {
        _error = widget.availableQuantity == 0
            ? 'Out of stock'
            : 'Enter 1-${widget.availableQuantity}';
      });
      return;
    }

    if (!widget.onSubmitted(quantity)) {
      setState(() => _error = 'Only ${widget.availableQuantity} available');
      return;
    }

    setState(() => _error = null);
    _focusNode.unfocus();
  }

  @override
  Widget build(BuildContext context) {
    final exceedsStock = widget.quantity > widget.availableQuantity;
    return SizedBox(
      width: 68,
      child: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          TextField(
            key: ValueKey('cart-quantity-field-${widget.donutId}'),
            controller: _controller,
            focusNode: _focusNode,
            textAlign: TextAlign.center,
            keyboardType: TextInputType.number,
            textInputAction: TextInputAction.done,
            inputFormatters: [
              FilteringTextInputFormatter.digitsOnly,
              TextInputFormatter.withFunction((oldValue, newValue) {
                if (newValue.text.isEmpty) return newValue;
                final value = int.tryParse(newValue.text);
                return value != null && value <= widget.availableQuantity
                    ? newValue
                    : oldValue;
              }),
            ],
            decoration: const InputDecoration(
              isDense: true,
              contentPadding: EdgeInsets.symmetric(vertical: 8),
              border: OutlineInputBorder(),
            ),
            onSubmitted: _submit,
          ),
          if (_error != null || exceedsStock)
            Text(
              _error ?? 'Only ${widget.availableQuantity} available',
              style: TextStyle(
                color: Theme.of(context).colorScheme.error,
                fontSize: 9,
              ),
              textAlign: TextAlign.center,
            ),
        ],
      ),
    );
  }
}
