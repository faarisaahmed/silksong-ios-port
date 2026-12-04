// iOS port: shrinks a skin's PNG in place (IOSPort.Mods.SkinScaling), for sprites drawn at PC size whose atlas the
// iPhone build stores smaller. Safe to call from several threads at once; written to a temporary file first so a
// crash never leaves half a PNG.
#import <UIKit/UIKit.h>
#include <algorithm>
#include <cmath>
#include <cstdio>

extern "C" int IOSPortScalePng(const char* path, double factor)
{
    @autoreleasepool
    {
        NSString* file = [NSString stringWithUTF8String:path];
        UIImage* original = [UIImage imageWithContentsOfFile:file];
        CGImageRef image = original.CGImage;
        if (image == NULL)
            return 0;

        // Rounded to nearest, halves up, like the build's scaler: the size the sprite's slot in the smaller atlas has.
        size_t width = (size_t)std::max(1.0, std::floor(CGImageGetWidth(image) * factor + 0.5));
        size_t height = (size_t)std::max(1.0, std::floor(CGImageGetHeight(image) * factor + 0.5));
        CGColorSpaceRef space = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
        CGContextRef context = CGBitmapContextCreate(NULL, width, height, 8, 0, space,
            kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
        CGColorSpaceRelease(space);
        if (context == NULL)
            return 0;
        CGContextSetInterpolationQuality(context, kCGInterpolationHigh);
        CGContextDrawImage(context, CGRectMake(0, 0, width, height), image);
        CGImageRef scaled = CGBitmapContextCreateImage(context);
        CGContextRelease(context);
        if (scaled == NULL)
            return 0;
        NSData* png = UIImagePNGRepresentation([UIImage imageWithCGImage:scaled]);
        CGImageRelease(scaled);

        NSString* temporary = [file stringByAppendingString:@".scaling"];
        if (png == nil || ![png writeToFile:temporary atomically:NO]
            || std::rename(temporary.fileSystemRepresentation, path) != 0)
        {
            std::remove(temporary.fileSystemRepresentation);
            return 0;
        }
        return 1;
    }
}
