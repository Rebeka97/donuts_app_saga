import 'package:donut_repository/donut_repository.dart';
import 'package:donuts_app/components/donut/donut_chip.dart';
import 'package:donuts_app/components/donut/donut_description_dialog.dart';
import 'package:donuts_app/components/donut/donut_picture.dart';
import 'package:donuts_app/components/donut/donut_price.dart';
import 'package:donuts_app/core/constants/app_colors.dart';
import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:donuts_app/core/constants/app_fonts.dart';
import 'package:donuts_app/core/constants/app_strings.dart';
import 'package:flutter/cupertino.dart';
import 'package:flutter/material.dart';

class DonutCard extends StatelessWidget {
  final Donut donut;
  final VoidCallback onTap;
  final VoidCallback? onAdd;

  const DonutCard({
    super.key,
    required this.donut,
    required this.onTap,
    this.onAdd,
  });

  static const EdgeInsets _horizontalPadding = EdgeInsets.symmetric(
    horizontal: AppDimens.spaceS,
  );

  @override
  Widget build(BuildContext context) {
    final borderRadius = BorderRadius.circular(AppDimens.radiusCard);
    final isSoldOut = donut.availableQuantity <= 0;

    return Material(
      elevation: AppDimens.elevation,
      color: AppColors.cardBackground,
      shape: RoundedRectangleBorder(borderRadius: borderRadius),
      clipBehavior: Clip.antiAlias,
      child: InkWell(
        borderRadius: borderRadius,
        onTap: onTap,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            SizedBox(
              height: 180,
              width: double.infinity,
              child: ClipRect(
                child: Transform.scale(
                  scale: 1.15,
                  child: DonutPicture(picture: donut.picture),
                ),
              ),
            ),
            Padding(
              padding: _horizontalPadding,
              child: Row(
                children: [
                  DonutChip(
                    label: donut.isFilled
                        ? AppStrings.filled
                        : AppStrings.notFilled,
                    active: donut.isFilled,
                    activeColor: AppColors.pink,
                  ),
                  const SizedBox(width: 6),
                  DonutChip(
                    label: donut.isGlazed
                        ? AppStrings.glazed
                        : AppStrings.notGlazed,
                    active: donut.isGlazed,
                    activeColor: AppColors.blue,
                  ),
                ],
              ),
            ),
            const SizedBox(height: AppDimens.spaceM),
            Padding(
              padding: _horizontalPadding,
              child: Text(
                donut.name,
                maxLines: 2,
                overflow: TextOverflow.ellipsis,
                style: const TextStyle(
                  fontWeight: FontWeight.bold,
                  fontSize: 20,
                  fontFamily: AppFonts.poiretOne,
                ),
              ),
            ),
            Expanded(
              child: InkWell(
                onTap: () => showDonutDescriptionDialog(context, donut),
                child: Padding(
                  padding: _horizontalPadding,
                  child: Text(
                    donut.description,
                    maxLines: AppDimens.descriptionMaxLines,
                    overflow: TextOverflow.ellipsis,
                    style: const TextStyle(
                      fontWeight: FontWeight.w300,
                      fontSize: 12,
                      fontFamily: AppFonts.roboto,
                      color: AppColors.mutedText,
                    ),
                  ),
                ),
              ),
            ),
            const SizedBox(height: AppDimens.spaceS),
            Padding(
              padding: const EdgeInsets.only(bottom: AppDimens.spaceM),
              child: Padding(
                padding: _horizontalPadding,
                child: Row(
                  children: [
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          FittedBox(
                            fit: BoxFit.scaleDown,
                            alignment: Alignment.centerLeft,
                            child: DonutPrice(
                              price: donut.price,
                              discount: donut.discount,
                              fontFamily: AppFonts.roboto,
                              direction: Axis.horizontal,
                              alignment: CrossAxisAlignment.center,
                            ),
                          ),
                          const SizedBox(height: 4),
                          Text(
                            isSoldOut
                                ? 'SOLD OUT'
                                : '${donut.availableQuantity} available',
                            style: TextStyle(
                              color: isSoldOut
                                  ? Theme.of(context).colorScheme.error
                                  : AppColors.mutedText,
                              fontSize: 12,
                              fontWeight: FontWeight.w600,
                            ),
                          ),
                        ],
                      ),
                    ),
                    if (!isSoldOut)
                      _AddButton(onPressed: onAdd ?? () {})
                    else
                      const SizedBox(width: AppDimens.addButtonSize),
                  ],
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _AddButton extends StatelessWidget {
  final VoidCallback onPressed;

  const _AddButton({required this.onPressed});

  @override
  Widget build(BuildContext context) {
    return IconButton.filled(
      tooltip: 'Add to cart',
      onPressed: onPressed,
      padding: EdgeInsets.zero,
      constraints: BoxConstraints.tight(
        const Size.square(AppDimens.addButtonSize),
      ),
      iconSize: AppDimens.addButtonIconSize,
      style: IconButton.styleFrom(
        backgroundColor: Colors.black,
        foregroundColor: Colors.white,
        shape: const CircleBorder(),
      ),
      icon: const Icon(CupertinoIcons.add),
    );
  }
}
