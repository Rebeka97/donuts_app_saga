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
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:http/http.dart' as http;

class CartScreen extends StatefulWidget {
  final Future<void> Function(CartState state)? onCheckout;
  final String orderServiceBaseUrl;

  const CartScreen({
    super.key,
    this.onCheckout,
    this.orderServiceBaseUrl = 'http://localhost:5101',
  });

  @override
  State<CartScreen> createState() => _CartScreenState();
}

class _CartScreenState extends State<CartScreen> {
  bool _isSubmitting = false;

  Future<void> _submitOrder(BuildContext context, CartState state) async {
    if (_isSubmitting || state.items.isEmpty) return;

    setState(() => _isSubmitting = true);

    final cartCubit = context.read<CartCubit>();

    try {
      var successMessage = widget.onCheckout == null
          ? 'Your order has been received.'
          : 'Your order has been placed successfully.';
      if (widget.onCheckout != null) {
        await widget.onCheckout!(state);
      } else {
        final payload = {
          'totalAmount': state.totalPrice,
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

        final uri = Uri.parse(
          '${widget.orderServiceBaseUrl.replaceAll(RegExp(r'/+$'), '')}/orders',
        );

        final response = await http.post(
          uri,
          headers: {'Content-Type': 'application/json'},
          body: jsonEncode(payload),
        );

        if (!context.mounted) return;

        if (response.statusCode < 200 || response.statusCode >= 300) {
          await _showOrderResult(
            context,
            succeeded: false,
            message:
                'The server could not accept your order (HTTP ${response.statusCode}). ${response.body}',
          );
          return;
        }

        try {
          final decoded = jsonDecode(response.body);
          if (decoded is Map<String, dynamic>) {
            final orderId = decoded['orderId'];
            final sagaState = decoded['state'];
            if (orderId != null || sagaState != null) {
              successMessage =
                  'Your order has been received${orderId != null ? ' (#$orderId)' : ''}${sagaState != null ? ' — $sagaState' : ''}.';
            }
          }
        } on FormatException catch (error) {
          debugPrint('Could not parse order response: $error');
        }
      }

      if (!context.mounted) return;
      cartCubit.clear();
      await _showOrderResult(context, succeeded: true, message: successMessage);
    } catch (e) {
      if (!context.mounted) return;
      await _showOrderResult(
        context,
        succeeded: false,
        message: 'We could not place your order. $e',
      );
    } finally {
      if (mounted) {
        setState(() => _isSubmitting = false);
      }
    }
  }

  Future<void> _showOrderResult(
    BuildContext context, {
    required bool succeeded,
    required String message,
  }) {
    final color = succeeded
        ? AppColors.pink
        : Theme.of(context).colorScheme.error;

    return showDialog<void>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        icon: Icon(
          succeeded ? Icons.check_circle_outline : Icons.error_outline,
          color: color,
          size: 52,
        ),
        title: Text(succeeded ? 'Order confirmed' : 'Order not placed'),
        content: Text(
          succeeded
              ? message
              : '$message\n\nYour cart is unchanged. Please try again.',
          textAlign: TextAlign.center,
        ),
        actionsAlignment: MainAxisAlignment.center,
        actions: [
          TextButton(
            onPressed: () {
              Navigator.of(dialogContext).pop();
              if (succeeded && Navigator.of(context).canPop()) {
                Navigator.of(context).pop();
              }
            },
            child: Text(succeeded ? 'Continue shopping' : 'Back to cart'),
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
                              icon: const Icon(CupertinoIcons.minus_circle),
                              onPressed: _isSubmitting
                                  ? null
                                  : () => context
                                        .read<CartCubit>()
                                        .updateQuantity(
                                          item.donut.donutId,
                                          item.quantity - 1,
                                        ),
                            ),
                            Text(
                              '${item.quantity}',
                              style: const TextStyle(
                                fontWeight: FontWeight.bold,
                                fontSize: 16,
                              ),
                            ),
                            IconButton(
                              icon: const Icon(CupertinoIcons.plus_circle),
                              onPressed: _isSubmitting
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
                        const SizedBox(height: AppDimens.spaceM),
                        SizedBox(
                          width: double.infinity,
                          height: AppDimens.detailsButtonHeight,
                          child: PrimaryButton(
                            label: _isSubmitting
                                ? 'Placing Order...'
                                : 'Place Order',
                            onPressed: _isSubmitting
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
