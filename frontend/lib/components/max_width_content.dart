import 'package:donuts_app/core/constants/app_dimens.dart';
import 'package:flutter/material.dart';

class MaxWidthContent extends StatelessWidget {
  final Widget child;
  final double maxWidth;

  const MaxWidthContent({
    super.key,
    required this.child,
    this.maxWidth = AppDimens.maxContentWidth,
  });

  @override
  Widget build(BuildContext context) {
    return Center(
      child: ConstrainedBox(
        constraints: BoxConstraints(maxWidth: maxWidth),
        child: child,
      ),
    );
  }
}
