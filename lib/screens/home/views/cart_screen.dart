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

class CartScreen extends StatelessWidget {
  final Future<void> Function(CartState state)? onCheckout;

  const CartScreen({super.key, this.onCheckout});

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
                    separatorBuilder: (_, __) =>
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
                              onPressed: () => context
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
                              onPressed: () => context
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
                              onPressed: () => context
                                  .read<CartCubit>()
                                  .removeDonut(item.donut.donutId),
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
                            label: 'Place Order',
                            onPressed: () async {
                              if (onCheckout != null) {
                                await onCheckout!(state);
                              }
                            },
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